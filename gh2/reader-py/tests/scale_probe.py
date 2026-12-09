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


def requirements_most(count=515_000, lines=1_100_000):
    """Both manifests as large as 128 MiB of entries allow: the ids of one are held while
    the lines of the other are matched against them."""
    one = h.node("plugin", [
        h.boolean("core", True), h.guid_item("id", h.instance(0x7A7A7A7A7A7A)), h.string("name", "G"),
        h.item("objects", -h.GUID, I32(0)), h.item("version", h.VERSION, I32(1) * 4)], index=0x6B6B6B6B)
    head, rest = one.split(I32(0x6B6B6B6B))
    middle, tail = rest.split(bytes.fromhex("7a7a7a7a7a7a"))
    plugins = b"".join(head + I32(k) + middle + k.to_bytes(6, "big") + tail for k in range(count))
    reqs = h.node("Requirements", [h.int32("count", count)], [plugins], n_children=count)
    text = b"".join(b'00000000-0000-4000-8000-%012x (1.2.3.4) "G"\n' % (k % count) for k in range(lines))
    return h.ghz(h.document([h.panel(0)]), reqs=reqs, extra=[Member("Plugins.txt", text)])


def plugins_big(count=1_000_000):
    lines = b"".join(b'STANDARD-390c-4df5-8778-%012x (2.0.0.0)    "Grasshopper"\r\n' % k for k in range(count))
    return h.ghz(h.document([h.panel(0)]), extra=[Member("Plugins.txt", lines)])


def many_documents(count=200_000):
    blobs = []
    inner = h.document([], name="InnerDocument")
    for k in range(count):
        blobs.append(h.blob(k, h.obj(h.PANEL, h.instance(k), [h.guid_item("InnerDocumentHash", h.instance(k))], [inner])))
    return h.ghz(h.node("Document", [], [h.node("Objects", [h.int32("No", count)], [b"".join(blobs)], n_children=count)]))


def nested_documents(count=124_000):
    """As many documents that carry a document as a million nodes hold. What each brings to
    the counts of its carrier is kept while its list is open, in case a later object is
    bound to it (description revision 4: the carriers in scope)."""
    leaf = h.document([], name="InnerDocument")
    held = h.guid_item("InnerDocumentHash", h.instance(7))
    blobs = []
    for k in range(count):
        middle = h.document([h.blob(0, h.obj(h.PANEL, h.instance(k), [held], [leaf]))], name="InnerDocument")
        own = h.guid_item("InnerDocumentHash", h.instance(1_000_000 + k))
        blobs.append(h.blob(k, h.obj(h.PANEL, h.instance(k), [own], [middle])))
    return h.ghz(h.node("Document", [], [h.node("Objects", [h.int32("No", count)], [b"".join(blobs)], n_children=count)]))


def bound_everywhere(count=120_000):
    """One document in the top list and as many clusters after it as fit, each carrying a
    document whose one object is bound to the first: every binding crosses into the list around."""
    one = h.guid_item("InnerDocumentHash", h.instance(7))
    first = h.blob(0, h.obj(h.PANEL, h.instance(0), [one], [h.document([h.panel(0, 5)], name="InnerDocument")]))
    blobs = [first]
    for k in range(1, count):
        inner = h.document([h.blob(0, h.obj(h.PANEL, h.instance(k), [one]))], name="InnerDocument")
        own = h.guid_item("InnerDocumentHash", h.instance(1_000_000 + k))
        blobs.append(h.blob(k, h.obj(h.PANEL, h.instance(k), [own], [inner])))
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


# --- texts that are six times their stored bytes once escaped (cli.md, "Bounded") ---------------

LONGEST = 4194304                       # string_bytes
ONES = b"\x01" * LONGEST                # each byte becomes \u0001
LONG_TEXT = h.length(LONGEST) + ONES


def digest_strings(n=15):
    elements = [LONG_TEXT] * n + [h.text("")] * (65 - n)
    return h.ghz(h.document([h.panel(0)], items=[h.array("Zz", h.STRING, elements)]))


def listed_strings(n=15):
    return h.ghz(h.document([h.panel(0)], items=[h.array("Zz", h.STRING, [LONG_TEXT] * n)]))


def long_strings(n=15):
    items = [h.item("Zz", h.STRING, LONG_TEXT, index=k) for k in range(n)]
    return h.ghz(h.document([h.panel(0)], items=items))


def long_node_names(n=15):
    kids = [b"\x02" + LONG_TEXT + I32(k) + b"\x00" + bytes(8) for k in range(n)]
    return h.ghz(h.node("Document", [], kids + [h.objects([h.panel(0)])]))


def long_item_names(n=15):
    items = [LONG_TEXT + I32(k) + I32(h.BOOLEAN) + b"\x00" for k in range(n)]
    return h.ghz(h.node("Document", items, [h.objects([h.panel(0)])]))


def _long_form(n):
    return I32(n) + LONG_TEXT * n + h.text("f") + h.text(".x")


def long_folders(n=7):
    import test_inspect as ti
    value = b"\x01" + _long_form(n) + b"\x01" + _long_form(n)
    items = [h.int32("DependencyIndex", 0), h.item("Dependency", h.FILEPATH, value, index=0)]
    return h.ghz(h.document([ti.listen(0, items)])), ti.TABLE


def long_plugin_name(size=60 << 20):
    line = b'STANDARD-390c-4df5-8778-eca7227dc7cb (1.0) "' + b"\x01" * size + b'"\n'
    return h.ghz(h.document([h.panel(0)]), extra=[Member("Plugins.txt", line)])


def long_plugin_lines(size=4 << 20, n=14):
    line = b'STANDARD-390c-4df5-8778-eca7227dc7cb (1.0) "' + b"\x01" * size + b'"\r\n'
    return h.ghz(h.document([h.panel(0)]), extra=[Member("Plugins.txt", line * n)])


def long_requirement_names(n=15):
    plugins = [h.node("plugin", [
        h.boolean("core", True), h.guid_item("id", h.instance(k)), h.item("name", h.STRING, LONG_TEXT),
        h.item("objects", -h.GUID, I32(0)), h.item("version", h.VERSION, I32(1) * 4)], index=k)
        for k in range(n)]
    reqs = h.node("Requirements", [h.int32("count", n)], plugins)
    return h.ghz(h.document([h.panel(0)]), reqs=reqs)


def long_declared_strings(n=15):
    """Texts in `declared`: one character outside the BMP and the rest ASCII, the form that
    takes the most memory once decoded, each escaped to six times its bytes."""
    import test_inspect as ti
    text = "\U0001F600".encode("utf-8") + b"\x01" * (LONGEST - 4)
    value = (h.STRING, h.length(LONGEST) + text)
    blobs = [ti.examined(k, ti.DTF, entries=(ti.PIVOT, ("FilePath", 10, value))) for k in range(n)]
    return h.ghz(h.document(blobs)), ti.TABLE


def long_bag_keys(n=15):
    import test_inspect as ti
    entries = [(ONES[:LONGEST - k - 1], 10, ti.sval("v")) for k in range(n)]
    return h.ghz(h.document([ti.examined(0, ti.SHOUT, entries=entries)])), ti.TABLE


def many_types(count=190_000):
    blobs = b"".join(h.blob(k, h.obj("%08x-1b2e-45d0-b808-a7806c466338" % k, h.instance(k))) for k in range(count))
    return h.ghz(h.node("Document", [], [h.node("Objects", [h.int32("No", count)], [blobs], n_children=count)]))


def many_examined(count=190_000):
    import test_inspect as ti
    one = ti.examined(0x7A7A7A7A, ti.SHOUT, n=0x112233445566,
                      entries=(ti.PIVOT, ("StreamPath", 10, ti.sval("C:\\a")), ("StreamData", 1, ti.bval(True))))
    head, rest = one.split(I32(0x7A7A7A7A))
    middle, tail = rest.split(bytes.fromhex("112233445566"))
    blobs = b"".join(head + I32(k) + middle + k.to_bytes(6, "big") + tail for k in range(count))
    doc = h.node("Document", [], [h.node("Objects", [h.int32("No", count)], [blobs], n_children=count)])
    return h.ghz(doc), ti.TABLE


def most_examined():
    """As many examined objects as one entry of 64 MiB holds."""
    import test_inspect as ti
    one = ti.examined(0, ti.SHOUT, entries=(ti.PIVOT, ("StreamPath", 10, ti.sval("C:\\a")), ("StreamData", 1, ti.bval(True))))
    return many_examined(67_000_000 // len(one))


def composite():
    """Everything a file may hold at once after its archive is let go: two node entries of
    64 MiB, a million nodes, 200,000 objects of as many types, a result that is refused for
    its length only when all of it but the last members has been written."""
    count = 200_000
    blobs = b"".join(h.blob(k, h.obj("%08x-1b2e-45d0-b808-a7806c466338" % k, h.instance(k))) for k in range(count))
    objects = h.node("Objects", [h.int32("No", count)], [blobs], n_children=count)
    leaves_n = 1_000_000 - 2 * count - 5
    leaves = b"".join(b"\x02\x01n" + I32(k) + b"\x00" + bytes(8) for k in range(leaves_n))
    items_n = (66_500_000 - len(objects) - len(leaves)) // 25
    filler = b"".join(b"\x00" + I32(k) + I32(h.DECIMAL) + bytes(16) for k in range(items_n))
    doc = h.node("Document", [], [objects, h.node("Zs", [filler], [leaves], n_items=items_n, n_children=leaves_n)])
    ids = 3_990_000
    plugin = h.node("plugin", [
        h.boolean("core", True), h.guid_item("id", h.PANEL), h.string("name", "G"),
        h.item("objects", -h.GUID, I32(ids) + b"".join(k.to_bytes(16, "little") for k in range(ids))),
        h.item("version", h.VERSION, I32(1) * 4)], index=0)
    reqs = h.node("Requirements", [h.int32("count", 1)], [plugin])
    return h.ghz(doc, reqs=reqs)


def worst_bytes():
    """The most bytes held at once: an archive at its limit that does not compress, expanding
    to an entry of its own size, beside another node entry of 64 MiB that compresses well."""
    def filler(count):
        return b"".join(b"\x00" + I32(k) + I32(h.DECIMAL) + bytes(16) for k in range(count))
    n = 2_600_000
    doc = h.document([h.panel(0)], extra_children=[h.node("Zs", [filler(n)], [], n_items=n)])
    count = 3_850_000
    plugin = h.node("plugin", [
        h.boolean("core", True), h.guid_item("id", h.PANEL), h.string("name", "G"),
        h.item("objects", -h.GUID, I32(count) + os.urandom(16 * count)),
        h.item("version", h.VERSION, I32(1) * 4)], index=0)
    reqs = h.node("Requirements", [h.int32("count", 1)], [plugin])
    return h.make_zip([Member("version", h.VERSION_ENTRY, method=0), Member("Document.root", doc),
                       Member("Requirements.root", reqs, method=0)])


def distributed_references(docs=600, targets=64):
    """V5-12 scale probe: one shared carrier referenced across many documents and targets."""
    carrier_id = h.instance(999_999)
    carrier = h.blob(0, h.obj(h.PANEL, h.instance(1), [h.guid_item("InnerDocumentHash", carrier_id)],
                              [h.document([h.panel(0, 5)], name="InnerDocument")]))
    blobs = [carrier]
    ref = h.guid_item("InnerDocumentHash", carrier_id)
    for k in range(1, docs):
        inner = h.document([h.blob(t, h.obj(h.PANEL, h.instance(k * 1000 + t), [ref])) for t in range(targets)],
                           name="InnerDocument")
        own = h.guid_item("InnerDocumentHash", h.instance(1_000_000 + k))
        blobs.append(h.blob(k, h.obj(h.PANEL, h.instance(k), [own], [inner])))
    return h.ghz(h.node("Document", [], [h.node("Objects", [h.int32("No", docs)], [b"".join(blobs)], n_children=docs)]))


CASES = {
    "many_nodes": many_nodes, "many_items": many_items, "nodes_and_items": nodes_and_items,
    "big_arrays": big_arrays, "path_bomb": path_bomb, "requirements_big": requirements_big,
    "requirements_many": requirements_many, "requirements_most": requirements_most, "plugins_big": plugins_big,
    "many_documents": many_documents, "nested_documents": nested_documents,
    "bound_everywhere": bound_everywhere, "many_objects": many_objects, "deep": deep,
    "honest_large_entry": honest_large_entry, "bomb_past_recorded_size": bomb_past_recorded_size,
    "bomb_recorded_one_gib": bomb_recorded_one_gib, "two_large_node_entries": two_large_node_entries,
    "digest_strings": digest_strings, "listed_strings": listed_strings, "long_strings": long_strings,
    "long_node_names": long_node_names, "long_item_names": long_item_names, "long_folders": long_folders,
    "long_plugin_name": long_plugin_name, "long_plugin_lines": long_plugin_lines,
    "long_requirement_names": long_requirement_names, "long_declared_strings": long_declared_strings,
    "long_bag_keys": long_bag_keys, "many_types": many_types, "many_examined": many_examined,
    "most_examined": most_examined, "worst_bytes": worst_bytes, "composite": composite,
    "distributed_references": distributed_references,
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


CEILING = 268435456


class _BasicLimits(ctypes.Structure):
    _fields_ = [("PerProcessUserTimeLimit", ctypes.c_longlong), ("PerJobUserTimeLimit", ctypes.c_longlong),
                ("LimitFlags", ctypes.c_ulong), ("MinimumWorkingSetSize", ctypes.c_size_t),
                ("MaximumWorkingSetSize", ctypes.c_size_t), ("ActiveProcessLimit", ctypes.c_ulong),
                ("Affinity", ctypes.c_size_t), ("PriorityClass", ctypes.c_ulong),
                ("SchedulingClass", ctypes.c_ulong)]


class _IoCounters(ctypes.Structure):
    _fields_ = [(name, ctypes.c_ulonglong) for name in (
        "ReadOperationCount", "WriteOperationCount", "OtherOperationCount",
        "ReadTransferCount", "WriteTransferCount", "OtherTransferCount")]


class _ExtendedLimits(ctypes.Structure):
    _fields_ = [("BasicLimitInformation", _BasicLimits), ("IoInfo", _IoCounters),
                ("ProcessMemoryLimit", ctypes.c_size_t), ("JobMemoryLimit", ctypes.c_size_t),
                ("PeakProcessMemoryUsed", ctypes.c_size_t), ("PeakJobMemoryUsed", ctypes.c_size_t)]


_JOB_EXTENDED = 9
_LIMIT_JOB_MEMORY = 0x200
_KILL_ON_JOB_CLOSE = 0x2000
_CREATE_SUSPENDED = 0x4


def _job(ceiling):
    """A Windows job whose processes may commit `ceiling` bytes between them, or None."""
    if os.name != "nt" or not ceiling:
        return None
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateJobObjectW.restype = ctypes.c_void_p
    kernel.CreateJobObjectW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p]
    kernel.SetInformationJobObject.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_ulong]
    kernel.AssignProcessToJobObject.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    kernel.QueryInformationJobObject.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p,
                                                 ctypes.c_ulong, ctypes.c_void_p]
    kernel.CloseHandle.argtypes = [ctypes.c_void_p]
    handle = kernel.CreateJobObjectW(None, None)
    if not handle:
        return None
    info = _ExtendedLimits()
    info.BasicLimitInformation.LimitFlags = _LIMIT_JOB_MEMORY | _KILL_ON_JOB_CLOSE
    info.JobMemoryLimit = ceiling
    if not kernel.SetInformationJobObject(handle, _JOB_EXTENDED, ctypes.byref(info), ctypes.sizeof(info)):
        kernel.CloseHandle(handle)
        return None
    return kernel, handle


def _job_peak(job):
    kernel, handle = job
    info = _ExtendedLimits()
    ok = kernel.QueryInformationJobObject(handle, _JOB_EXTENDED, ctypes.byref(info), ctypes.sizeof(info), None)
    kernel.CloseHandle(handle)
    return info.PeakJobMemoryUsed if ok else None


def run(args, out_path, ceiling=CEILING):
    """Run the command line. With a ceiling (Windows) the process runs in a job that may
    commit that many bytes, as the acceptance worker's does; the figure returned first is
    then the job's own peak, otherwise the process's peak commit."""
    job = _job(ceiling)
    start = time.perf_counter()
    with open(out_path, "wb") as out:
        # the base interpreter, not a virtual environment's launcher: the figure must be the reader's
        python = getattr(sys, "_base_executable", None) or sys.executable
        process = subprocess.Popen([python, "-I", "-c",
                                    "import sys; sys.path.insert(0, %r); "
                                    "from rook_gh2_reader.__main__ import main; sys.exit(main())" % ROOT] + args,
                                   cwd=ROOT, stdout=out, stderr=subprocess.PIPE,
                                   creationflags=_CREATE_SUSPENDED if job else 0)
        if job:
            assigned = job[0].AssignProcessToJobObject(job[1], int(process._handle))
            ctypes.WinDLL("ntdll").NtResumeProcess(ctypes.c_void_p(int(process._handle)))
            if not assigned:
                job[0].CloseHandle(job[1])
                job = None
        _, err = process.communicate()
    elapsed = time.perf_counter() - start
    commit, working = _peak(process)
    if job:
        commit = _job_peak(job) or commit
    size = os.path.getsize(out_path)
    with open(out_path, "rb") as f:
        head = f.read(160)
    return process.returncode, elapsed, commit, working, size, head, err, bool(job)


def probe(path, table, limits, tmp, worst):
    for command in (["inspect", path, "--table", table, "--limits", limits],
                    ["tree", path, "--limits", limits]):
        code, elapsed, commit, working, size, head, err, in_job = run(command, os.path.join(tmp, "out.bin"))
        flag = ""
        if elapsed > 20 or (commit or 0) > CEILING or code not in (0, 3):
            flag = "   <-- OVER THE CEILING OR FAILED"
        if size > 33554432:
            flag += "   (output over 33,554,432 bytes)"
        print("  %-7s exit %d  %6.2fs  %s %s MiB  working set %s MiB  output %d bytes%s" % (
            command[0], code, elapsed, "job peak" if in_job else "commit",
            "?" if commit is None else "%.0f" % (commit / 1048576),
            "?" if working is None else "%.0f" % (working / 1048576), size, flag), flush=True)
        if code == 3:
            print("          " + head.decode("utf-8", "replace"))
        if err:
            print("          stderr: " + err.decode("utf-8", "replace")[-400:])
        best = worst.setdefault(command[0], [0, "", 0.0, ""])
        if (commit or 0) > best[0]:
            best[0], best[1] = commit, os.path.basename(path)
        if elapsed > best[2]:
            best[2], best[3] = elapsed, os.path.basename(path)


def main(names):
    worst = {}
    with tempfile.TemporaryDirectory() as tmp:
        limits = os.path.join(tmp, "limits.json")
        with open(limits, "w", encoding="utf-8") as f:
            json.dump(h.limits(), f)
        for name in names or list(CASES):
            if os.path.isfile(name):                    # a file that exists: probed as it is
                print("%s: %d bytes" % (name, os.path.getsize(name)), flush=True)
                table = os.path.join(tmp, "table.json")
                with open(table, "w", encoding="utf-8") as f:
                    json.dump(h.EMPTY_TABLE, f)
                probe(name, table, limits, tmp, worst)
                continue
            t0 = time.perf_counter()
            made = CASES[name]()
            data, table_data = made if isinstance(made, tuple) else (made, h.EMPTY_TABLE)
            table = os.path.join(tmp, "table.json")
            with open(table, "w", encoding="utf-8") as f:
                json.dump(table_data, f)
            path = os.path.join(tmp, name + ".ghz")
            with open(path, "wb") as f:
                f.write(data)
            built = time.perf_counter() - t0
            print("%s: archive %d bytes (built in %.1fs)" % (name, len(data), built), flush=True)
            del data, made
            probe(path, table, limits, tmp, worst)
            os.remove(path)
    for command, (commit, where, elapsed, slowest) in worst.items():
        print("worst %-7s %.0f MiB (%s), %.2fs (%s)" % (command, commit / 1048576, where, elapsed, slowest))


if __name__ == "__main__":
    main(sys.argv[1:])
