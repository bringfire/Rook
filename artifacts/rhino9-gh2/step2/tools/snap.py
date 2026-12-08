# Step 2 — a read-only snapshot of a profile, and the comparison of two.
#   python -I snap.py narrow <out.json>       python -I snap.py wide <out.json>
#   python -I snap.py compare <a.json> <b.json> [--allow <prefix> ...]      exit 1 if a difference lies outside the allowed prefixes
# narrow: Rook's plug-in records (by id, or any record whose values name Rook) for Rhino 8 and 9, every scheme;
#         the files of Rook's plug-in folders with size, write time and SHA-256; settings lines naming Rook's ids;
#         Windows' uninstall entry for Rook.
# wide:   a listing (path and size; registry: key, value names, data) of everything McNeel and Rook keep per user.
import hashlib, json, os, sys
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reg, s2env  # noqa: E402

UNINSTALL = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\{E9A3F2B1-4C5D-6E7F-8A9B-0C1D2E3F4A5B}_is1"


def lp(p):
    p = str(p)
    return p if p.startswith("\\\\?\\") else "\\\\?\\" + os.path.abspath(p)


def manifest(d: Path):
    out = {}
    if not d.exists():
        return None
    for base, _dirs, files in os.walk(lp(d)):
        for f in files:
            full = os.path.join(base, f)
            rel = full[len(lp(d)):].lstrip("\\")
            try:
                st = os.stat(full)
                h = hashlib.sha256()
                with open(full, "rb") as fh:
                    for chunk in iter(lambda: fh.read(1 << 20), b""):
                        h.update(chunk)
                out[rel] = [st.st_size, st.st_mtime_ns, h.hexdigest()]
            except OSError as e:
                out[rel] = [-1, 0, "unreadable: %s" % e.__class__.__name__]
    return out


def file_places(roots):
    a = roots.appdata
    return {"rhino8-rook": a / "8.0" / "Plug-ins" / "RookNative", "rhino9-ordinary": a / "9.0" / "Plug-ins" / "RookNative",
            "rhino9-package": a / "packages" / "9.0" / "Rook", "rhino8-package": a / "packages" / "8.0" / "Rook",
            "rhino9-rook2": a / "9.0" / "Plug-ins" / "Rook2"}


def _names_rook(tree):
    for vals in tree.values():
        for _kind, data in vals.values():
            if isinstance(data, str) and "rook" in data.lower():
                return True
    return False


def plugin_records(roots):
    out = {}
    for hname, hive, base in (("HKCU", reg.HKCU, roots.reg), ("HKLM", reg.HKLM, roots.reg_hklm)):
        if not base:
            continue
        for ver in ("8.0", "9.0"):
            vkey = base + "\\" + ver
            holders = [(vkey + r"\Plug-Ins", "")]
            holders += [(vkey + "\\" + s + r"\Plug-ins", s) for s in reg.subkeys(vkey, hive) if s.lower().startswith("scheme")]
            for holder, scheme in holders:
                for sub in reg.subkeys(holder, hive):
                    if hive is reg.HKLM and sub.lower() not in s2env.IDS:
                        continue                      # machine-wide records are read by id only (107 of McNeel's own)
                    tree = reg.read_tree(holder + "\\" + sub, hive)
                    if tree and (sub.lower() in s2env.IDS or _names_rook(tree)):
                        out[("%s|%s|%s|%s" % (hname, ver, scheme, sub)).lower()] = tree
    return out


def settings_lines(roots):
    out = {}
    for ver in ("8.0", "9.0"):
        d = roots.appdata / ver / "settings"
        if not d.exists():
            continue
        for f in sorted(d.glob("*.xml")):
            hits = []
            try:
                for n, line in enumerate(f.read_text(encoding="utf-8", errors="replace").splitlines(), 1):
                    if any(i in line.lower() for i in s2env.IDS):
                        hits.append([n, line.strip()[:200]])
            except OSError as e:
                hits.append([0, "unreadable: %s" % e.__class__.__name__])
            out["%s|%s" % (ver, f.name)] = hits
    return out


def narrow(roots):
    return {"kind": "narrow", "user": os.environ.get("USERNAME", ""), "records": plugin_records(roots),
            "files": {k: manifest(v) for k, v in file_places(roots).items()}, "settings": settings_lines(roots),
            "uninstall": None if roots.test else reg.read_tree(UNINSTALL)}


def compare(a, b):
    """Every difference between two narrow snapshots, each as 'section|where|what: detail'."""
    d = []
    ra, rb = a["records"], b["records"]
    for k in sorted(set(ra) | set(rb)):
        if k not in ra:
            d.append("records|%s|record added" % k)
        elif k not in rb:
            d.append("records|%s|record removed" % k)
        else:
            for rel in sorted(set(ra[k]) | set(rb[k])):
                va, vb = ra[k].get(rel), rb[k].get(rel)
                if va is None or vb is None:
                    d.append("records|%s|key %s: %s" % (k, rel or "(itself)", "added" if va is None else "removed"))
                    continue
                for name in sorted(set(va) | set(vb)):
                    if va.get(name) != vb.get(name):
                        d.append("records|%s|%s\\%s: %r -> %r" % (k, rel, name, va.get(name), vb.get(name)))
    for place in sorted(set(a["files"]) | set(b["files"])):
        fa, fb = a["files"].get(place) or {}, b["files"].get(place) or {}
        for rel in sorted(set(fa) | set(fb)):
            if rel not in fa:
                d.append("files|%s|%s: added" % (place, rel))
            elif rel not in fb:
                d.append("files|%s|%s: removed" % (place, rel))
            elif fa[rel][2] != fb[rel][2] or fa[rel][0] != fb[rel][0]:
                d.append("files|%s|%s: content changed" % (place, rel))
            elif fa[rel][1] != fb[rel][1]:
                d.append("files|%s|%s: written again with the same content" % (place, rel))
    for k in sorted(set(a["settings"]) | set(b["settings"])):
        if a["settings"].get(k) != b["settings"].get(k):
            d.append("settings|%s|lines naming Rook's ids: %r -> %r" % (k, a["settings"].get(k), b["settings"].get(k)))
    if a.get("uninstall") != b.get("uninstall"):
        d.append("uninstall|entry|changed")
    return d


def split_allowed(diffs, allowed_prefixes):
    inside = [x for x in diffs if any(x.lower().startswith(p.lower()) for p in allowed_prefixes)]
    return inside, [x for x in diffs if x not in inside]


def _listing(d: Path, depth=None):
    out = {}
    if not d.exists():
        return out
    root = lp(d)
    for base, dirs, files in os.walk(root):
        rel = base[len(root):].lstrip("\\")
        if depth is not None and rel.count("\\") >= depth:
            dirs[:] = []
        out[os.path.join(str(d), rel) + "\\"] = -1
        for f in files:
            try:
                out[os.path.join(str(d), rel, f)] = os.path.getsize(os.path.join(base, f))
            except OSError:
                out[os.path.join(str(d), rel, f)] = -2
    return out


def wide(roots):
    files = {}
    for d, depth in ((roots.appdata, None), (roots.localappdata, None), (roots.programdata, 4), (roots.rook_local, 2), (roots.rook_roaming, 2), (roots.temp_rook, 1)):
        files.update(_listing(d, depth))
    return {"kind": "wide", "user": os.environ.get("USERNAME", ""), "files": files, "registry": reg.read_tree(roots.reg) or {}}


def compare_wide(a, b, ignore=()):
    d = []
    for k in sorted(set(a["files"]) | set(b["files"])):
        if any(s.lower() in k.lower() for s in ignore):
            continue
        if k not in a["files"]:
            d.append("file added: %s" % k)
        elif k not in b["files"]:
            d.append("file removed: %s" % k)
        elif a["files"][k] != b["files"][k]:
            d.append("file size changed: %s" % k)
    for k in sorted(set(a["registry"]) | set(b["registry"])):
        if any(s.lower() in k.lower() for s in ignore):
            continue
        if k not in a["registry"]:
            d.append("key added: %s" % k)
        elif k not in b["registry"]:
            d.append("key removed: %s" % k)
        elif a["registry"][k] != b["registry"][k]:
            names = [n for n in set(a["registry"][k]) | set(b["registry"][k]) if a["registry"][k].get(n) != b["registry"][k].get(n)]
            d.append("values changed in %s: %s" % (k, ", ".join(sorted(names))))
    return d


def save(obj, path):
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    Path(path).write_text(json.dumps(obj, indent=1, sort_keys=True), encoding="utf-8")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    cmd = sys.argv[1] if len(sys.argv) > 1 else ""
    if cmd in ("narrow", "wide"):
        save({"narrow": narrow, "wide": wide}[cmd](s2env.real_roots()), sys.argv[2]); print("written:", sys.argv[2])
    elif cmd == "compare":
        a, b = (json.loads(Path(p).read_text(encoding="utf-8")) for p in sys.argv[2:4])
        allow = sys.argv[sys.argv.index("--allow") + 1:] if "--allow" in sys.argv else []
        diffs = compare(a, b) if a["kind"] == "narrow" else compare_wide(a, b)
        inside, outside = split_allowed(diffs, allow)
        for x in outside:
            print("OUTSIDE ", x)
        for x in inside:
            print("allowed ", x)
        print("differences: %d outside the allowed places, %d inside" % (len(outside), len(inside)))
        sys.exit(1 if outside else 0)
    else:
        print(__doc__ or "usage: snap.py narrow|wide <out.json> | compare <a> <b> [--allow prefix ...]"); sys.exit(2)
