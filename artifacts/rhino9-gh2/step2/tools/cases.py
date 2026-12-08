# Step 2 — put one prepared state into a disposable profile. A case is a list of steps:
#   {"files": "ordinary9" | "package9" | "rhino8"}
#   {"records9": {"ids": ["native","companion"], "target": "ordinary9"|"package9"|"missing", "load_protection": "installer"|"absent"|0}}
#   {"records8": {}}
# The records are the ones the Rook 1.8.0 installer writes (records-1.8.0.json, made from installer\RookSetup.iss by
# gen_records.py), with the version and the plug-in folder put in.
import os, shutil, sys
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reg, s2env  # noqa: E402
from snap import lp  # noqa: E402

BS = chr(92)
GUID = {"native": s2env.ROOK_NATIVE, "companion": s2env.ROOK_COMPANION}
NOT_FOR_RHINO9 = ("net48", "net7.0")       # as the package staged on the owner's machine: native at the root, net8.0 only


def place(roots, name):
    a = roots.appdata
    return {"ordinary9": a / "9.0" / "Plug-ins" / "RookNative", "package9": a / "packages" / "9.0" / "Rook" / "1.8.0",
            "rhino8": a / "8.0" / "Plug-ins" / "RookNative", "missing": a / "9.0" / "Plug-ins" / "RookNative-not-there"}[name]


def _copy_files(payload: Path, dest: Path, full: bool):
    src = payload / "files"
    if dest.exists():
        raise FileExistsError("%s is already there: a case starts from a restored baseline" % dest)
    def skip(d, names):
        return [n for n in names if not full and Path(d) == Path(lp(src)) and n in NOT_FOR_RHINO9]
    shutil.copytree(lp(src), lp(dest), copy_function=shutil.copy2, ignore=skip)


def _write_records(roots, table, ver, plugin_dir: Path, ids, load_protection="installer"):
    for which in ids:
        base = roots.reg + r"\%s\Plug-Ins\%s" % (ver, GUID[which])
        reg.delete_tree(base)
        for rel, name, kind, data in table[which]:
            if name is None:                               # a key the installer makes with no value in it
                reg.write_tree(base + (BS + rel if rel else ""), {"": {}})
                continue
            if name == "LoadProtection":
                if load_protection == "absent":
                    continue
                if load_protection != "installer":
                    data = int(load_protection)
            if isinstance(data, str):
                data = data.replace("{VER}", ver).replace("{PLUGIN_DIR}", str(plugin_dir))
            reg.set_value(base + ("\\" + rel if rel else ""), name, kind, data)


def prepare(case, roots, payload: Path, table):
    s2env.require_disposable(roots, "preparing case %s" % case.get("id"))
    for step in case["steps"]:
        if "files" in step:
            kind = step["files"]
            if kind not in ("ordinary9", "package9", "rhino8"):
                raise ValueError("unknown file layout: %s" % kind)
            dest = place(roots, kind)
            dest.parent.mkdir(parents=True, exist_ok=True)
            _copy_files(payload, dest, full=(kind == "rhino8"))
            if kind == "package9":
                shutil.copy2(payload / "package-markers" / "manifest.yml", dest / "manifest.yml")
                shutil.copy2(payload / "package-markers" / "manifest.txt", dest.parent / "manifest.txt")
        elif "records9" in step:
            r = step["records9"]
            _write_records(roots, table, "9.0", place(roots, r["target"]), r["ids"], r.get("load_protection", "installer"))
        elif "records8" in step:
            _write_records(roots, table, "8.0", place(roots, "rhino8"), ["native", "companion"])
        else:
            raise ValueError("unknown step: %r" % (step,))
