"""A manual probe, not a test: runs the command line on large and hostile archives built here
and prints wall time, peak memory and outcome for each.

    python tests/scale_probe.py [case ...]

The acceptance ceiling is 268,435,456 bytes of memory, 20 seconds and 33,554,432 bytes of
output. Windows only for the memory figure (peak commit of the child process).
"""

import ctypes
import json
import os
import struct
import subprocess
import sys
import tempfile
import time
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)
sys.path.insert(0, ROOT)

import helpers as h          # noqa: E402
from helpers import Member   # noqa: E402

I32 = struct.Struct("<i").pack


def many_nodes(count=999_000):
    leaves = b"".join(b"\x02\x01n" + I32(k) + b"\x00" + bytes(8) for k in range(count))
    extra = h.node("Zs", [], [leaves], n_children=count)
    return h.ghz(h.document([h.panel(0)], extra_children=[extra]))


def many_items(count=3_999_000):
    items = b"".join(b"\x00" + I32(k) + I32(1) + b"\x00" for k in range(count))
    extra = h.node("Zs", [items], [], n_items=count)
    return h.ghz(h.document([h.panel(0)], extra_children=[extra]))


def nodes_and_items():
    leaves = b"".join(b"\x02\x01n" + I32(k) + b"\x00" + bytes(8) for k in range(990_000))
    items = b"".join(b"\x00" + I32(k) + I32(1) + b"\x00" for k in range(3_990_000))
    extra = h.node("Zs", [items], [leaves], n_items=3_990_000, n_children=990_000)
    return h.ghz(h.document([h.panel(0)], extra_children=[extra]))


def big_arrays():
    items = [h.item("a", -h.FLOAT64, I32(4_000_000) + os.urandom(1 << 20) * 30 + bytes(32_000_000 - (30 << 20))),
             h.item("s", -h.STRING, I32(4_000_000) + bytes(4_000_000)),
             h.item("t", -h.INT32, I32(4_000_000) + bytes(16_000_000))]
    return h.ghz(h.document([h.panel(0)], items=items))


def path_bomb(count=60_000_000):
    value = b"\x01" + I32(count - 2) + bytes(count) + b"\x00"
    return h.ghz(h.document([h.panel(0)], items=[h.item("p", h.FILEPATH, value)]))


def requirements_big(count=4_000_000):
    plugin = h.node("plugin", [
        h.boolean("core", True), h.guid_item("id", h.PANEL), h.string("name", "G"),
        h.item("objects", -h.GUID, I32(count) + os.urandom(16) * count),
        h.item("version", h.VERSION, I32(1) * 4)], index=0)
    reqs = h.node("Requirements", [h.int32("count", 1)], [plugin])
    return h.ghz(h.document([h.panel(0)]), reqs=reqs)


def requirements_many(count=450_000):
    plugins = b"".join(h.node("plugin", [
        h.boolean("core", True), h.guid_item("id", h.instance(k)), h.string("name", "G"),
        h.item("objects", -h.GUID, I32(0)), h.item("version", h.VERSION, I32(1) * 4)], index=k)
        for k in range(count))
    reqs = h.node("Requirements", [h.int32("count", count)], [plugins], n_children=count)
    lines = b"".join(b'%08x-0000-4000-8000-%012x (1.2.3.4) "G"\n' % (0, k) for k in range(count))
    return h.ghz(h.document([h.panel(0)]), reqs=reqs, extra=[Member("Plugins.txt", lines)])


def plugins_big(count=1_000_000):
    lines = b"".join(b'STANDARD-390c-4df5-8778-%012x (2.0.0.0)    "Grasshopper"\r\n' % k for k in range(count))
    return h.ghz(h.document([h.panel(0)]), extra=[Member("Plugins.txt", lines)])


def many_documents(count=200_000):
    blobs = []
    inner = h.document([], name="InnerDocument")
    for k in range(count):
        blobs.append(h.blob(k, h.obj(h.PANEL, h.instance(k), [h.guid_item("InnerDocumentHash", h.instance(k))], [inner])))
    return h.ghz(h.node("Document", [], [h.node("Objects", [h.int32("No", count)], [b"".join(blobs)], n_children=count)]))


def many_objects(count=190_000):
    blobs = b"".join(h.panel(k) for k in range(count))
    return h.ghz(h.node("Document", [], [h.node("Objects", [h.int32("No", count)], [blobs], n_children=count)]))


def deep(count=100_000):
    data = b""
    for _ in range(count):
        data = b"\x02\x01x" + I32(-1) + b"\x00" + I32(0) + I32(1) + data if data else h.node("x")
    return h.ghz(data)


def _zeros_deflated(size):
    c = zlib.compressobj(6, zlib.DEFLATED, -15)
    out = []
    block = bytes(1 << 20)
    crc = 0
    for _ in range(size >> 20):
        out.append(c.compress(block))
        crc = zlib.crc32(block, crc)
    out.append(c.flush())
    return b"".join(out), crc


def honest_large_entry():
    payload, crc = _zeros_deflated(64 << 20)
    big = Member("big.bin", b"", payload=payload, usize=64 << 20, crc=crc)
    return h.ghz(h.document([h.panel(0)]), extra=[big])


def bomb_past_recorded_size():
    payload, crc = _zeros_deflated(1 << 30)
    big = Member("big.bin", b"", payload=payload, usize=64 << 20, crc=crc)
    return h.ghz(h.document([h.panel(0)]), extra=[big])


def bomb_recorded_one_gib():
    payload, crc = _zeros_deflated(1 << 30)
    big = Member("big.bin", b"", payload=payload, usize=1 << 30, crc=crc)
    return h.ghz(h.document([h.panel(0)]), extra=[big])


def two_large_node_entries():
    def filler(count):
        return b"".join(b"\x00" + I32(k) + I32(h.DECIMAL) + bytes(16) for k in range(count))
    n = 2_600_000                       # 25 bytes an item: 65 MB an entry
    doc = h.document([h.panel(0)], extra_children=[h.node("Zs", [filler(n)], [], n_items=n)])
    reqs = h.node("Requirements", [h.int32("count", 0)], [])
    return h.ghz(doc, reqs=reqs)


CASES = {
    "many_nodes": many_nodes, "many_items": many_items, "nodes_and_items": nodes_and_items,
    "big_arrays": big_arrays, "path_bomb": path_bomb, "requirements_big": requirements_big,
    "requirements_many": requirements_many, "plugins_big": plugins_big,
    "many_documents": many_documents, "many_objects": many_objects, "deep": deep,
    "honest_large_entry": honest_large_entry, "bomb_past_recorded_size": bomb_past_recorded_size,
    "bomb_recorded_one_gib": bomb_recorded_one_gib, "two_large_node_entries": two_large_node_entries,
}


class _Counters(ctypes.Structure):
    _fields_ = [("cb", ctypes.c_ulong), ("PageFaultCount", ctypes.c_ulong),
                ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]


def _peak(process):
    if os.name != "nt":
        return None, None
    counters = _Counters()
    counters.cb = ctypes.sizeof(counters)
    psapi = ctypes.WinDLL("psapi")
    psapi.GetProcessMemoryInfo.argtypes = [ctypes.c_void_p, ctypes.POINTER(_Counters), ctypes.c_ulong]
    if not psapi.GetProcessMemoryInfo(int(process._handle), ctypes.byref(counters), counters.cb):
        return None, None
    return counters.PeakPagefileUsage, counters.PeakWorkingSetSize


def run(args, out_path):
    start = time.perf_counter()
    with open(out_path, "wb") as out:
        # the base interpreter, not a virtual environment's launcher: the figure must be the reader's
        python = getattr(sys, "_base_executable", None) or sys.executable
        process = subprocess.Popen([python, "-I", "-c",
                                    "import sys; sys.path.insert(0, %r); "
                                    "from rook_gh2_reader.__main__ import main; sys.exit(main())" % ROOT] + args,
                                   cwd=ROOT, stdout=out, stderr=subprocess.PIPE)
        _, err = process.communicate()
    elapsed = time.perf_counter() - start
    commit, working = _peak(process)
    size = os.path.getsize(out_path)
    with open(out_path, "rb") as f:
        head = f.read(160)
    return process.returncode, elapsed, commit, working, size, head, err


def main(names):
    with tempfile.TemporaryDirectory() as tmp:
        limits = os.path.join(tmp, "limits.json")
        table = os.path.join(tmp, "table.json")
        with open(limits, "w", encoding="utf-8") as f:
            json.dump(h.limits(), f)
        with open(table, "w", encoding="utf-8") as f:
            json.dump(h.EMPTY_TABLE, f)
        for name in names or list(CASES):
            t0 = time.perf_counter()
            data = CASES[name]()
            path = os.path.join(tmp, name + ".ghz")
            with open(path, "wb") as f:
                f.write(data)
            built = time.perf_counter() - t0
            print("%s: archive %d bytes (built in %.1fs)" % (name, len(data), built), flush=True)
            del data
            for command in (["inspect", path, "--table", table, "--limits", limits],
                            ["tree", path, "--limits", limits]):
                code, elapsed, commit, working, size, head, err = run(command, os.path.join(tmp, "out.bin"))
                flag = ""
                if elapsed > 20 or (commit or 0) > 268435456:
                    flag = "   <-- OVER THE CEILING"
                if size > 33554432:
                    flag += "   (output over 33,554,432 bytes)"
                print("  %-7s exit %d  %6.2fs  commit %s MiB  working set %s MiB  output %d bytes%s" % (
                    command[0], code, elapsed,
                    "?" if commit is None else "%.0f" % (commit / 1048576),
                    "?" if working is None else "%.0f" % (working / 1048576), size, flag), flush=True)
                if code == 3:
                    print("          " + head.decode("utf-8", "replace"))
                if err:
                    print("          stderr: " + err.decode("utf-8", "replace")[-400:])
            os.remove(path)


if __name__ == "__main__":
    main(sys.argv[1:])
