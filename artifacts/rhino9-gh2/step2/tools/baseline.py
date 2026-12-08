# Step 2 — record Rhino 9's per-user state (and Rook's footprint for Rhino 8) and put it back.
# Only in the test tree or in the disposable test account (s2env.require_disposable).
import json, os, shutil, stat, sys
from pathlib import Path

BS = chr(92)
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reg, s2env  # noqa: E402
from snap import lp  # noqa: E402


def _rmtree(d: Path):
    if not d.exists():
        return
    def onerror(fn, path, _exc):
        os.chmod(path, stat.S_IWRITE); fn(path)
    shutil.rmtree(lp(d), onerror=onerror)
    if d.exists():
        raise OSError("could not remove %s (is Rhino still running?)" % d)


def _copytree(src: Path, dst: Path):
    shutil.copytree(lp(src), lp(dst), copy_function=shutil.copy2)


def _actual(key):
    """The key's path with the leaf spelled as the registry has it (names keep their case)."""
    parent, leaf = key.rsplit(BS, 1)
    for s in reg.subkeys(parent):
        if s.lower() == leaf.lower():
            return parent + BS + s
    return key


def _absent_parents(roots, d: Path):
    """Folders above d, inside the profile, that are not there: restore removes them again if they are left empty."""
    out, p = [], d.parent
    tops = (roots.appdata, roots.localappdata)
    while p not in tops and any(t in p.parents for t in tops):
        if not p.exists():
            out.append(str(p))
        p = p.parent
    return out


def clear_managed(roots):
    """Make the profile look, in the managed places, as if Rhino 9 had never run and Rook were not there."""
    s2env.require_disposable(roots, "clearing Rhino 9's per-user state")
    m = s2env.managed(roots)
    for k in m["reg"]:
        reg.delete_tree(k)
    for d in m["dirs"]:
        _rmtree(d)


def record(roots, name):
    m = s2env.managed(roots)
    store = roots.store / name
    tmp = roots.store / (name + ".recording")
    _rmtree(tmp)
    tmp.mkdir(parents=True)
    index = {"name": name, "reg": [], "dirs": []}
    for i, k in enumerate(m["reg"]):
        tree = reg.read_tree(k)
        (tmp / ("reg_%d.json" % i)).write_text(json.dumps(tree), encoding="utf-8")
        index["reg"].append({"key": k, "present": tree is not None, "spelled": _actual(k)})
    for i, d in enumerate(m["dirs"]):
        if d.exists():
            _copytree(d, tmp / ("dir_%d" % i))
        index["dirs"].append({"dir": str(d), "present": d.exists(), "absent_parents": _absent_parents(roots, d)})
    (tmp / "index.json").write_text(json.dumps(index, indent=1), encoding="utf-8")
    _rmtree(store)
    os.replace(tmp, store)          # a baseline exists whole or not at all
    return index


def restore(roots, name):
    s2env.require_disposable(roots, "restoring baseline '%s'" % name)
    store = roots.store / name
    index_file = store / "index.json"
    if not index_file.exists():
        raise FileNotFoundError("baseline '%s' was never recorded (%s)" % (name, index_file))
    index = json.loads(index_file.read_text(encoding="utf-8"))
    m = s2env.managed(roots)
    if [e["key"] for e in index["reg"]] != m["reg"] or [e["dir"] for e in index["dirs"]] != [str(d) for d in m["dirs"]]:
        raise ValueError("baseline '%s' was recorded for other places than this profile's" % name)
    for i, e in enumerate(index["reg"]):
        reg.delete_tree(e["key"])
        if e["present"]:
            reg.write_tree(e["spelled"], json.loads((store / ("reg_%d.json" % i)).read_text(encoding="utf-8")))
    for i, e in enumerate(index["dirs"]):
        _rmtree(Path(e["dir"]))
        if e["present"]:
            Path(e["dir"]).parent.mkdir(parents=True, exist_ok=True)
            _copytree(store / ("dir_%d" % i), Path(e["dir"]))
        for parent in e["absent_parents"]:              # deepest first
            if os.path.isdir(parent) and not os.listdir(parent):
                os.rmdir(parent)


def recorded(roots, name):
    return (roots.store / name / "index.json").exists()
