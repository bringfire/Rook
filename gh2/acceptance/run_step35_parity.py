"""Strict zero-skip Step 3.5 parity acceptance runner for R1 (C#) and R2 (Python).

Verifies:
1. Contract revisions & schema/table/limits invariants (never skips; never uses `assert` so `python -O` enforces everything).
2. Exact byte-for-byte parity on `inspect` and `tree` across all 231 shipped Rhino 9.1 examples, empty `stderr` on exits 0/3,
   schema validation against `rook.gh2.inspection/2`, and non-vacuous coverage assertions.
3. Exact byte-for-byte parity on synthetic Step 3.5 cases (Listen/Shout/EmapShader/PersistentData including UTF-16 sorting,
   sibling PersistentData, nested PersistentData suppression, InnerDocument ownership & exclusion, duplicate/non-string/array tau;
   V5-11 zero shared_references; V5-10 refusal wording; V5-9 multi-byte UTF-8 boundary truncation).
4. Job-bounded execution via `gh2/acceptance/bounded_run.ps1` in batch mode across synthetic cases and shipped Emap examples.
"""
from __future__ import annotations

import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import jsonschema

HERE = Path(__file__).resolve().parent
GH2 = HERE.parent
REPO = GH2.parent
CONTRACTS = GH2 / "contracts"
TABLE_PATH = CONTRACTS / "examined-types-table.json"
LIMITS_PATH = CONTRACTS / "limits.json"
REFUSALS_PATH = CONTRACTS / "refusal-codes.json"
SCHEMA_PATH = CONTRACTS / "inspection-result.schema.json"
BOUNDED_PS1 = HERE / "bounded_run.ps1"

R1_EXE = GH2 / "reader-cs" / "Rook.Gh2.Reader.Cli" / "bin" / "Release" / "net8.0" / "Rook.Gh2.Reader.Cli.exe"
R2_CWD = GH2 / "reader-py"
EXAMPLES_DIR = Path(r"C:\Program Files\Rhino 9\Plug-ins\Grasshopper2\Documentation\English\Example Files")

sys.path.insert(0, str(GH2 / "reader-py" / "tests"))
import helpers as h  # noqa: E402

I32 = struct.Struct("<i").pack
F32 = struct.Struct("<f").pack
F64 = struct.Struct("<d").pack

LISTEN_ID = "00000000-0400-48a6-95da-69f309009e06"
SHOUT_ID = "00000000-0f71-4e41-9379-bbc5c94e3bfb"
EMAP_ID = "00000000-4297-45b6-a1b8-e52854f8797c"
PLAIN_ID = "00000000-7c09-46f9-aa88-8c49817f7173"


def _require(condition: bool, message: str) -> None:
    if not condition:
        raise RuntimeError(message)


def _varint(n: int) -> bytes:
    out = bytearray()
    while n >= 0x80:
        out.append((n & 0x7F) | 0x80)
        n >>= 7
    out.append(n)
    return bytes(out)


def _utf8_text(s: str) -> bytes:
    raw = s.encode("utf-8")
    return _varint(len(raw)) + raw


def _path_form(form) -> bytes:
    if form is None:
        return b"\x00"
    folders, file_name, ext = form
    return b"\x01" + I32(len(folders)) + b"".join(_utf8_text(f) for f in folders) + _utf8_text(file_name) + _utf8_text(ext)


def _filepath_bytes(abs_form, rel_form) -> bytes:
    return _path_form(abs_form) + _path_form(rel_form)


def _default_item_for_type(name: str, vtype: str, index: int = -1):
    if vtype == "Boolean":
        return h.boolean(name, False, index=index)
    if vtype == "Integer32":
        return h.int32(name, 0, index=index)
    if vtype == "Float32":
        return h.item(name, h.FLOAT32, F32(0.0), index=index)
    if vtype == "Float64":
        return h.item(name, h.FLOAT64, F64(0.0), index=index)
    if vtype == "Float32[]":
        return h.item(name, -h.FLOAT32, I32(2) + bytes(8), index=index)
    if vtype == "Guid128":
        return h.guid_item(name, h.instance(100), index=index)
    if vtype == "Guid128[]":
        return h.item(name, -h.GUID, I32(0), index=index)
    if vtype == "String":
        return h.string(name, "", index=index)
    raise RuntimeError(f"Unsupported required default value_type: {vtype} for {name}")


def _build_examined_blob(
    table: dict,
    type_id: str,
    blob_index: int,
    instance_n: int,
    *,
    obj_overrides: dict | None = None,
    obj_indexed: list | None = None,
    bag_extra: list[tuple[str, int, int, bytes]] | None = None,
    extra_obj_children: list | None = None,
) -> bytes:
    """Build a valid GH2 blob satisfying every `presence == 'always'` requirement in `table`."""
    row = next(r for r in table["types"] if r["type_id"] == type_id)

    node_items: dict[str, dict[str, bytes]] = {"blob": {}, "obj": {}}
    child_multiplicity: dict[str, str] = {"blob": "one", "obj": "one"}
    for f in row["fields"]:
        if f["presence"] == "always":
            node_items.setdefault(f["path"], {})[f["name"]] = _default_item_for_type(f["name"], f["value_types"][0])

    bag_entries_by_path: dict[str, dict[str, tuple[int, int, bytes]]] = {}
    for c in row["children"]:
        p = c["path"]
        child_multiplicity[p] = c["multiplicity"]
        if c["multiplicity"] != "one" or "[*]" in p:
            continue
        node_items.setdefault(p, {})
        for f in c["fields"]:
            if f["presence"] != "always":
                continue
            if f["channel"] == "keyed-bag":
                vtype = f["value_types"][0]
                if vtype == "Float32[]":
                    code, raw = -h.FLOAT32, I32(2) + bytes(8)
                elif vtype == "Boolean":
                    code, raw = h.BOOLEAN, b"\x00"
                elif vtype == "String":
                    code, raw = h.STRING, h.text("")
                elif vtype == "Integer32":
                    code, raw = h.INT32, I32(0)
                elif vtype == "Guid128":
                    code, raw = h.GUID, bytes(16)
                else:
                    raise RuntimeError(f"Unsupported required bag type {vtype} on {p}.{f['name']}")
                bag_entries_by_path.setdefault(p, {})[f["name"]] = (f["typ"][0], code, raw)
            else:
                node_items[p][f["name"]] = _default_item_for_type(f["name"], f["value_types"][0])

    node_items["obj"]["__ioid"] = h.guid_item("__ioid", type_id)
    node_items["obj"]["id"] = h.guid_item("id", h.instance(instance_n))
    if obj_overrides:
        node_items["obj"].update(obj_overrides)

    if bag_extra:
        target = bag_entries_by_path.setdefault("obj/CustomValues", {})
        for k, typ, code, raw in bag_extra:
            target[k] = (typ, code, raw)

    def build_node_tree(path: str, seg_name: str, index: int = -1, extra_items=(), extra_children=()):
        items_map = dict(node_items.get(path, {}))
        children_nodes = list(extra_children)
        if path in bag_entries_by_path:
            entries = sorted(bag_entries_by_path[path].items())
            items_map["Count"] = h.int32("Count", len(entries))
            bag_items = list(items_map.values())
            for i, (k, (typ, code, raw)) in enumerate(entries):
                bag_items.append(h.string("Key", k, index=i))
                bag_items.append(h.int32("Typ", typ, index=i))
                bag_items.append(h.item("Val", code, raw, index=i))
            item_list = bag_items + list(extra_items)
        else:
            item_list = list(items_map.values()) + list(extra_items)

        prefix = path + "/"
        direct_child_paths = [
            cp for cp, mult in child_multiplicity.items()
            if mult == "one" and cp.startswith(prefix) and "/" not in cp[len(prefix):]
        ]
        for cp in direct_child_paths:
            children_nodes.append(build_node_tree(cp, cp.rsplit("/", 1)[1]))
        return h.node(seg_name, sorted(item_list, key=h._item_key), sorted(children_nodes, key=h._node_key), index=index)

    obj_node = build_node_tree(
        "obj", "obj", index=-1,
        extra_items=obj_indexed or (),
        extra_children=extra_obj_children or (),
    )
    blob_items = list(node_items["blob"].values())
    return h.node("blob", sorted(blob_items, key=h._item_key), [obj_node], index=blob_index)


def _run_reader(reader: str, args: list[str]) -> tuple[int, bytes, bytes]:
    if reader == "r1":
        cmd = [str(R1_EXE)] + args
        cwd = str(GH2)
    else:
        cmd = [sys.executable, "-E", "-s", "-m", "rook_gh2_reader"] + args
        cwd = str(R2_CWD)
    p = subprocess.run(cmd, cwd=cwd, capture_output=True, timeout=60)
    return p.returncode, p.stdout, p.stderr


def _check_prereqs() -> tuple[dict, dict, dict, dict, list[Path], str]:
    _require(R1_EXE.is_file(), f"Missing Release R1 CLI binary: {R1_EXE}")
    _require(BOUNDED_PS1.is_file(), f"Missing bounded_run.ps1: {BOUNDED_PS1}")
    for p in (TABLE_PATH, LIMITS_PATH, REFUSALS_PATH, SCHEMA_PATH):
        _require(p.is_file(), f"Missing contract file: {p}")

    table = json.loads(TABLE_PATH.read_text(encoding="utf-8"))
    limits = json.loads(LIMITS_PATH.read_text(encoding="utf-8"))
    refusals = json.loads(REFUSALS_PATH.read_text(encoding="utf-8"))
    schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))

    _require(table.get("revision") == "4", f"Expected table revision '4', got {table.get('revision')!r}")
    _require(refusals.get("revision") == "4", f"Expected refusal-codes revision '4', got {refusals.get('revision')!r}")
    _require(schema.get("$id") == "rook.gh2.inspection/2", f"Unexpected schema $id: {schema.get('$id')!r}")
    _require(schema["$defs"]["result"]["properties"]["schema"]["const"] == "rook.gh2.inspection/2", "Schema result const mismatch")

    _require(EXAMPLES_DIR.is_dir(), f"Missing Rhino 9.1 example directory: {EXAMPLES_DIR}")
    ghz_files = sorted(EXAMPLES_DIR.glob("*.ghz"), key=lambda p: p.name.lower())
    _require(len(ghz_files) == 231, f"Expected 231 shipped .ghz files, found {len(ghz_files)}")

    shell = shutil.which("pwsh") or shutil.which("powershell")
    _require(bool(shell), "Neither pwsh nor powershell found on PATH for bounded_run.ps1")
    return table, limits, refusals, schema, ghz_files, shell


def _verify_shipped_examples(ghz_files: list[Path], validator) -> list[str]:
    table_arg = str(TABLE_PATH)
    limits_arg = str(LIMITS_PATH)

    def check_one(path: Path):
        p_str = str(path)
        r1_in = _run_reader("r1", ["inspect", p_str, "--table", table_arg, "--limits", limits_arg])
        r2_in = _run_reader("r2", ["inspect", p_str, "--table", table_arg, "--limits", limits_arg])
        r1_tr = _run_reader("r1", ["tree", p_str, "--limits", limits_arg])
        r2_tr = _run_reader("r2", ["tree", p_str, "--limits", limits_arg])
        return path.name, r1_in, r2_in, r1_tr, r2_tr

    workers = max(2, min(8, (os.cpu_count() or 4)))
    with ThreadPoolExecutor(max_workers=workers) as pool:
        results = list(pool.map(check_one, ghz_files))

    diffs = []
    read_count = 0
    refused_files = []
    listen_count = 0
    shout_count = 0
    emap_count = 0
    emap_with_map = 0
    pd_count = 0

    for name, (c1, o1, e1), (c2, o2, e2), (tc1, to1, te1), (tc2, to2, te2) in results:
        if c1 != c2:
            diffs.append(f"{name}: inspect exit code mismatch R1={c1} R2={c2}")
            continue
        if o1 != o2:
            diffs.append(f"{name}: inspect stdout bytes differ (len R1={len(o1)}, R2={len(o2)})")
            continue
        if e1 or e2:
            diffs.append(f"{name}: inspect stderr non-empty on exit {c1}: R1={e1!r} R2={e2!r}")
        if te1 or te2:
            diffs.append(f"{name}: tree stderr non-empty: R1={te1!r} R2={te2!r}")

        if c1 == 0:
            read_count += 1
            if tc1 != 0 or tc2 != 0:
                diffs.append(f"{name}: tree exit mismatch R1={tc1} R2={tc2}")
            elif not to1 or to1 != to2:
                diffs.append(f"{name}: tree output empty or differs")
            doc = json.loads(o1.decode("utf-8"))
            validator.validate(doc)
            if doc["schema"] != "rook.gh2.inspection/2":
                diffs.append(f"{name}: wrong schema {doc['schema']!r}")
            for d in doc["declared"]:
                if d["kind"] == "listen":
                    listen_count += 1
                elif d["kind"] == "shout":
                    shout_count += 1
                elif d["kind"] == "emap_shader":
                    emap_count += 1
                    if d.get("environment_map") is not None:
                        emap_with_map += 1
            pd_count += len(doc["persistent_data"])
        elif c1 == 3:
            doc = json.loads(o1.decode("utf-8"))
            validator.validate(doc)
            refused_files.append((name, doc.get("refused", {}).get("code")))
            if tc1 != 3 or tc2 != 3:
                diffs.append(f"{name}: refused tree expected exit 3, got R1={tc1} R2={tc2}")
            elif not to1 or to1 != to2:
                diffs.append(f"{name}: refused tree mismatch R1={len(to1)} R2={len(to2)}")
            else:
                tdoc = json.loads(to1.decode("utf-8"))
                validator.validate(tdoc)
                if tdoc.get("refused", {}).get("code") != "format_version_unsupported":
                    diffs.append(f"{name}: refused tree code mismatch {tdoc!r}")
        else:
            diffs.append(f"{name}: unexpected exit {c1} stderr={e1!r} / {e2!r}")

    _require(not diffs, f"{len(diffs)} shipped parity failures; first 5: {diffs[:5]}")
    _require(read_count == 230, f"Expected 230 read shipped files, got {read_count}")
    _require(refused_files == [("Group.ghz", "format_version_unsupported")], f"Unexpected refusals: {refused_files}")
    _require(listen_count == 22, f"Expected 22 shipped listen declarations, got {listen_count}")
    _require(shout_count == 16, f"Expected 16 shipped shout declarations, got {shout_count}")
    _require(emap_count >= 2 and emap_with_map >= 2, f"Expected >=2 emap_shader with environment_map, got {emap_count}/{emap_with_map}")
    _require(pd_count == 1415, f"Expected 1415 persistent_data entries across shipped files, got {pd_count}")

    return [
        f"shipped=231 (read={read_count}, refused={len(refused_files)} Group.ghz format_version_unsupported)",
        f"coverage listen={listen_count}, shout={shout_count}, emap_shader={emap_count} (with_map={emap_with_map}), persistent_data={pd_count}",
    ]


def _verify_synthetic_and_bounded(table: dict, limits: dict, validator, shell: str) -> list[str]:
    cluster_id = next(r["type_id"] for r in table["types"] if r["kind"] == "cluster")
    with tempfile.TemporaryDirectory(prefix="rook-step35-") as tmp:
        td = Path(tmp)
        table_arg = str(TABLE_PATH)
        limits_arg = str(LIMITS_PATH)

        # 1. Combined Listen / Shout / EmapShader / PersistentData synthetic archive
        pd_listen = h.node("PersistentData", [h.string("τ", "System.Double")],
                           [h.node("Branch", [h.string("τ", "System.Int32")], [], index=0)])
        listen_blob = _build_examined_blob(
            table, LISTEN_ID, 0, 10,
            obj_overrides={
                "ClusterBoundary": h.int32("ClusterBoundary", 1),
                "FallbackName": h.string("FallbackName", "fb-alpha"),
                "UserName": h.string("UserName", "  00000000-1111-2222-3333-444444444444 *αβγ*  "),
            },
            obj_indexed=[
                h.item("Dependency", h.FILEPATH, _filepath_bytes((["C:", "proj"], "p", ".ghz"), (["."], "p", ".ghz")), index=0),
            ],
            extra_obj_children=[pd_listen],
        )
        shout_blob = _build_examined_blob(
            table, SHOUT_ID, 1, 11,
            obj_overrides={
                "ClusterBoundary": h.int32("ClusterBoundary", 2),
                "FallbackName": h.string("FallbackName", "fb-shout"),
                "UserName": h.string("UserName", "GridSpacing"),
            },
            bag_extra=[
                ("StreamBackup", 1, h.BOOLEAN, b"\x00"),
                ("StreamData", 1, h.BOOLEAN, b"\x01"),
                ("StreamPath", 10, h.STRING, h.text(r"C:\out\data.csv")),
            ],
        )
        emap_blob = _build_examined_blob(
            table, EMAP_ID, 2, 12,
            obj_overrides={"EnvironmentMap": h.string("EnvironmentMap", r"C:\maps\studio.exr")},
        )
        # Sibling A PersistentData: duplicate tau, non-string Integer32 tau, String[] array tau,
        # nested PersistentData (must NOT emit separate entry; tau becomes twig), and InnerDocument (must skip).
        pd_sibling_a = h.node(
            "PersistentData",
            sorted([
                h.string("τ", "Z.Last", index=0),
                h.string("τ", "Z.Last", index=1),
                h.string("τ", "\uE000.Tree", index=2),
                h.string("τ", "\U00010000.Tree", index=3),
                h.int32("τ", 42, index=4),
                h.item("τ", -h.STRING, I32(1) + _utf8_text("Ignored.Array"), index=5),
            ], key=h._item_key),
            sorted([
                h.node("InnerDocument", [h.string("τ", "Leak.From.Inner")], []),
                h.node("Nested", [], [
                    h.node("PersistentData", [h.string("τ", "Nested.Twig")], []),
                ]),
            ], key=h._node_key),
        )
        pd_sibling_b = h.node(
            "PersistentData",
            [h.string("τ", "B.Tree")],
            [
                h.node("b", [h.string("τ", "\uE000.Twig")], [], index=0),
                h.node("b", [h.string("τ", "\U00010000.Twig")], [], index=1),
            ],
        )
        unexamined_blob = h.blob(3, h.obj(PLAIN_ID, h.instance(13), [], sorted([
            h.node("CustomA", [], [pd_sibling_a]),
            h.node("Parameters", [], [h.node("in", [], [h.node("i", [], [pd_sibling_b], index=1)])]),
        ], key=h._node_key)))

        inner_obj = h.blob(0, h.obj(PLAIN_ID, h.instance(14), [], [
            h.node("PersistentData", [h.string("τ", "Inner.Tree")], [
                h.node("Branch", [h.string("τ", "Inner.Twig")], [], index=0),
            ]),
        ]))
        cluster_blob = _build_examined_blob(
            table, cluster_id, 4, 15,
            obj_overrides={"InnerDocumentHash": h.guid_item("InnerDocumentHash", "0f0f0f0f-0b0b-0c0c-0d0d-0e0e0e0e0e0e")},
            extra_obj_children=[h.document([inner_obj], name="InnerDocument")],
        )
        synth_good = td / "listen_shout_emap_persistent.ghz"
        synth_good.write_bytes(h.ghz(h.document([listen_blob, shout_blob, emap_blob, unexamined_blob, cluster_blob])))

        # 2. V5-11 zero shared_references carrier archive
        zero_limits_path = td / "limits_zero_refs.json"
        zero_limits = json.loads(json.dumps(limits))
        zero_limits["limits"]["shared_references"]["value"] = 0
        zero_limits_path.write_text(json.dumps(zero_limits), encoding="utf-8")

        carrier_blob = _build_examined_blob(
            table, cluster_id, 0, 20,
            obj_overrides={"InnerDocumentHash": h.guid_item("InnerDocumentHash", "0a0a0a0a-0b0b-0c0c-0d0d-0e0e0e0e0e0e")},
            extra_obj_children=[h.document([h.blob(0, h.obj(PLAIN_ID, h.instance(21)))], name="InnerDocument")],
        )
        synth_v5_11 = td / "v5_11_zero_shared_refs.ghz"
        synth_v5_11.write_bytes(h.ghz(h.document([carrier_blob])))

        # 3. V5-10 unresolved reference archive
        unresolved_blob = _build_examined_blob(
            table, cluster_id, 0, 30,
            obj_overrides={"InnerDocumentHash": h.guid_item("InnerDocumentHash", "0b0b0b0b-0b0b-0c0c-0d0d-0e0e0e0e0e0e")},
        )
        synth_v5_10 = td / "v5_10_unresolved_ref.ghz"
        synth_v5_10.write_bytes(h.ghz(h.document([unresolved_blob])))

        # 4. V5-9 long unlisted child name crossing UTF-8 byte 512 ("obj/" + 506 ASCII + 3-byte €)
        long_child = h.node(("a" * 506) + ("€" * 35), [], [])
        long_shout_blob = _build_examined_blob(
            table, SHOUT_ID, 0, 40,
            extra_obj_children=[long_child],
        )
        synth_v5_9 = td / "v5_9_long_unlisted_child.ghz"
        synth_v5_9.write_bytes(h.ghz(h.document([long_shout_blob])))

        cases = [
            ("synthetic_schema_v2", synth_good, limits_arg, 0, None),
            ("synthetic_v5_11", synth_v5_11, str(zero_limits_path), 3, "too_many_shared_references"),
            ("synthetic_v5_10", synth_v5_10, limits_arg, 3, "shared_reference_unresolved"),
            ("synthetic_v5_9", synth_v5_9, limits_arg, 3, "examined_field_unexpected"),
        ]

        for label, ghz_path, lim_path, want_exit, want_code in cases:
            c1, o1, e1 = _run_reader("r1", ["inspect", str(ghz_path), "--table", table_arg, "--limits", lim_path])
            c2, o2, e2 = _run_reader("r2", ["inspect", str(ghz_path), "--table", table_arg, "--limits", lim_path])
            _require(c1 == want_exit and c2 == want_exit, f"{label}: exits R1={c1} R2={c2} err={e1!r}/{e2!r}")
            _require(e1 == b"" and e2 == b"", f"{label}: inspect non-empty stderr R1={e1!r} R2={e2!r}")
            _require(o1 == o2, f"{label}: R1 vs R2 inspect byte mismatch")

            tc1, to1, te1 = _run_reader("r1", ["tree", str(ghz_path), "--limits", lim_path])
            tc2, to2, te2 = _run_reader("r2", ["tree", str(ghz_path), "--limits", lim_path])
            _require(tc1 == 0 and tc2 == 0, f"{label}: expected tree exit 0, got R1={tc1} R2={tc2}")
            _require(te1 == b"" and te2 == b"", f"{label}: tree non-empty stderr R1={te1!r} R2={te2!r}")
            _require(bool(to1) and to1 == to2, f"{label}: R1 vs R2 tree empty or byte mismatch")

            parsed = json.loads(o1.decode("utf-8"))
            validator.validate(parsed)
            if want_exit == 0:
                _require(parsed["schema"] == "rook.gh2.inspection/2", f"Unexpected schema {parsed['schema']!r}")
                dec = parsed["declared"]
                _require([d["kind"] for d in dec] == ["listen", "shout", "emap_shader", "cluster"], f"Unexpected kinds: {dec}")
                _require(dec[0]["cluster_boundary"] == 1, "listen cluster_boundary mismatch")
                _require(dec[0]["fallback_name"] == "fb-alpha", "listen fallback_name mismatch")
                _require(dec[0]["user_name"] == "  00000000-1111-2222-3333-444444444444 *αβγ*  ", "listen user_name mismatch")
                _require(len(dec[0]["slots"]) == 1, "listen slots mismatch")
                _require(dec[1]["cluster_boundary"] == 2, "shout cluster_boundary mismatch")
                _require(dec[1]["fallback_name"] == "fb-shout", "shout fallback_name mismatch")
                _require(dec[1]["user_name"] == "GridSpacing", "shout user_name mismatch")
                _require(dec[1]["stream_path"] == r"C:\out\data.csv", "shout stream_path mismatch")
                _require(dec[2]["environment_map"] == r"C:\maps\studio.exr", "emap_shader environment_map mismatch")
                expected_pd = [
                    {
                        "doc": "",
                        "index": 0,
                        "path": "obj/PersistentData",
                        "tree_types": ["System.Double"],
                        "twig_types": ["System.Int32"],
                    },
                    {
                        "doc": "",
                        "index": 3,
                        "path": "obj/CustomA/PersistentData",
                        "tree_types": ["Z.Last", "\U00010000.Tree", "\uE000.Tree"],
                        "twig_types": ["Nested.Twig"],
                    },
                    {
                        "doc": "",
                        "index": 3,
                        "path": "obj/Parameters/in/i[1]/PersistentData",
                        "tree_types": ["B.Tree"],
                        "twig_types": ["\U00010000.Twig", "\uE000.Twig"],
                    },
                    {
                        "doc": "/4",
                        "index": 0,
                        "path": "obj/PersistentData",
                        "tree_types": ["Inner.Tree"],
                        "twig_types": ["Inner.Twig"],
                    },
                ]
                _require(parsed["persistent_data"] == expected_pd, f"persistent_data mismatch: {parsed['persistent_data']}")
            else:
                ref = parsed["refused"]
                _require(ref["code"] == want_code, f"{label}: got code {ref['code']!r}")
                if want_code == "shared_reference_unresolved":
                    _require("no carrier in scope stores" in ref["cause"], f"Unexpected V5-10 cause: {ref['cause']!r}")
                elif want_code == "examined_field_unexpected":
                    want_cause = (
                        "object 0 of document  stores a field its type is not known to store: obj/"
                        + ("a" * 506)
                        + "…(623 bytes)"
                    )
                    _require(ref["cause"] == want_cause, f"Unexpected V5-9 cause: {ref['cause']!r}")

        bounded_targets = list(cases) + [
            ("shipped_Emap", EXAMPLES_DIR / "Emap.ghz", limits_arg, 0, None),
            ("shipped_MeshTorus", EXAMPLES_DIR / "MeshTorus.ghz", limits_arg, 0, None),
        ]
        batch = []
        out_dir = td / "bounded"
        out_dir.mkdir()
        for label, ghz_path, lim_path, want_exit, _ in bounded_targets:
            for rname in ("r1", "r2"):
                if rname == "r1":
                    cmd = [str(R1_EXE), "inspect", str(ghz_path), "--table", table_arg, "--limits", lim_path]
                else:
                    cmd = [sys.executable, "-E", "-s", "-m", "rook_gh2_reader",
                           "inspect", str(ghz_path), "--table", table_arg, "--limits", lim_path]
                batch.append({
                    "id": f"{label}__{rname}",
                    "command": cmd,
                    "out_file": str(out_dir / f"{label}__{rname}.out"),
                    "err_file": str(out_dir / f"{label}__{rname}.err"),
                })

        batch_file = td / "batch.json"
        result_file = td / "results.jsonl"
        batch_file.write_text(json.dumps(batch), encoding="utf-8")

        ps_cmd = [
            shell, "-NoProfile", "-File", str(BOUNDED_PS1),
            "-MemoryBytes", "268435456",
            "-Seconds", "20",
            "-OutputBytes", "33554432",
            "-BatchFile", str(batch_file),
            "-ResultFile", str(result_file),
        ]
        ps_res = subprocess.run(ps_cmd, cwd=str(R2_CWD), capture_output=True, text=True, timeout=180)
        _require(ps_res.returncode == 0, f"bounded_run.ps1 failed ({ps_res.returncode}): {ps_res.stdout}\n{ps_res.stderr}")

        lines = [json.loads(line) for line in result_file.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
        by_id = {row["id"]: row for row in lines}
        _require(len(by_id) == len(bounded_targets) * 2, f"Expected {len(bounded_targets) * 2} batch rows, got {len(by_id)}")
        for label, _, _, want_exit, _ in bounded_targets:
            row1 = by_id[f"{label}__r1"]
            row2 = by_id[f"{label}__r2"]
            _require(row1["ended_by"] == "exit" and row1["exit_code"] == want_exit, f"bounded r1 {label}: {row1}")
            _require(row2["ended_by"] == "exit" and row2["exit_code"] == want_exit, f"bounded r2 {label}: {row2}")
            e1_b = (out_dir / f"{label}__r1.err").read_bytes()
            e2_b = (out_dir / f"{label}__r2.err").read_bytes()
            _require(e1_b == b"" and e2_b == b"", f"bounded non-empty stderr on {label}: R1={e1_b!r} R2={e2_b!r}")
            b1 = (out_dir / f"{label}__r1.out").read_bytes()
            b2 = (out_dir / f"{label}__r2.out").read_bytes()
            _require(b1 == b2 and len(b1) > 0, f"bounded parity mismatch on {label}")

    return [
        "synthetic=4 parity cases OK",
        f"bounded_run.ps1 batch={len(bounded_targets) * 2} runs OK (256 MiB / 20s / 32 MiB ceiling)",
    ]


def main() -> int:
    table, limits, refusals, schema, ghz_files, shell = _check_prereqs()
    validator_cls = jsonschema.validators.validator_for(schema)
    validator_cls.check_schema(schema)
    validator = validator_cls(schema)

    lines = _verify_shipped_examples(ghz_files, validator)
    lines.extend(_verify_synthetic_and_bounded(table, limits, validator, shell))
    for line in lines:
        print("PASS:", line)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
