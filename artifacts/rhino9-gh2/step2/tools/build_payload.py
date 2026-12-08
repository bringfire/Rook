# Step 2 — make the payload and the records table for Task 4. Run once, by the owner's own user (it reads that profile).
#   python -I build_payload.py
# Payload = the plug-in files the Rook 1.8.0 setup wrote on 2026-11-21, as listed in its own log, copied from where it
# wrote them. A file is taken only if it is still as the setup left it: its write time equals the "time stamp of our
# file" in the log (the setup keeps the source's time), and, where the release manifest gives a hash, the hash agrees.
# Records = installer\RookSetup.iss, [Registry] lines for Rook's two plug-in ids, with the version and folder left open.
import glob, hashlib, json, os, re, shutil, sys
from datetime import datetime
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import reg, s2env  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")
REPO = s2env.STEP2.parents[2]
PLUG = Path(os.environ["APPDATA"]) / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative"
OUT = s2env.STEP2 / "payload" / "1.8.0"
BS = chr(92)


def sha(p):
    h = hashlib.sha256()
    with open(p, "rb") as fh:
        for c in iter(lambda: fh.read(1 << 20), b""):
            h.update(c)
    return h.hexdigest()


# ---- the setup log
logs = sorted(glob.glob(os.path.join(os.environ["TEMP"], "Setup Log 2026-11-21 #*.txt")))
log = Path(logs[-1])
lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
assert any("Rook-Setup-1.8.0.exe" in x for x in lines[:8]), "this is not the 1.8.0 setup's log"
prefix = str(PLUG).lower() + BS
wrote, cur = {}, None
for x in lines:
    m = re.search(r"Dest filename: (.+)$", x)
    if m:
        cur = m.group(1).strip() if m.group(1).strip().lower().startswith(prefix) else None
        continue
    m = re.search(r"Time stamp of our file: (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+)", x)
    if m and cur:
        wrote[cur[len(prefix):]] = m.group(1)
        cur = None
print("setup log: %s — %d plug-in files written under %s" % (log.name, len(wrote), PLUG))

# ---- the release manifest's hashes
man = json.loads((REPO / "installer" / "output" / "release-manifest-1.8.0.json").read_text(encoding="utf-8-sig"))
man_text = json.dumps(man).lower()

if OUT.exists():
    shutil.rmtree(OUT)
(OUT / "files").mkdir(parents=True)
files, changed, in_manifest = {}, [], 0
for rel, stamp in sorted(wrote.items()):
    src = PLUG / rel
    if not src.exists():
        changed.append("%s: listed by the setup, not there now" % rel); continue
    want = datetime.strptime(stamp, "%Y-%m-%d %H:%M:%S.%f").timestamp()
    off = abs(src.stat().st_mtime - want)
    if off > 2.5 and abs(off - 3600) > 2.5:      # exactly one hour apart = the log prints a summer file's time without daylight saving
        changed.append("%s: written again since the setup (%s now, %s then)" % (rel, datetime.fromtimestamp(src.stat().st_mtime), stamp)); continue
    dst = OUT / "files" / rel
    dst.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(src, dst)
    files[rel] = sha(dst)
    in_manifest += files[rel] in man_text
not_listed = [str(p.relative_to(PLUG)) for p in PLUG.rglob("*") if p.is_file() and str(p.relative_to(PLUG)) not in wrote]
for must in ("RookNative.rhp", "net8.0\\Rook.rhp", "net48\\Rook.rhp", "net7.0\\Rook.rhp"):
    assert must in files and files[must] in man_text, "%s is missing or its hash is not in the release manifest" % must

staged = Path(os.environ["APPDATA"]) / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
(OUT / "package-markers").mkdir()
shutil.copy2(staged / "manifest.txt", OUT / "package-markers" / "manifest.txt")
shutil.copy2(staged / "1.8.0" / "manifest.yml", OUT / "package-markers" / "manifest.yml")

(OUT / "payload-manifest.json").write_text(json.dumps({
    "what": "the plug-in files Rook-Setup-1.8.0.exe wrote on 2026-11-21, unchanged since (write time equals the setup log's)",
    "setup_log": log.name, "source": str(PLUG), "files": files, "hash_found_in_release_manifest": in_manifest,
    "left_out_because_changed_or_missing": changed, "in_the_folder_but_not_written_by_the_setup": not_listed,
    "package_markers_from": str(staged)}, indent=1), encoding="utf-8")
print("payload: %d files copied; %d of them have their hash in the release manifest" % (len(files), in_manifest))
print("left out (changed or missing): %d %s" % (len(changed), changed[:4]))
print("in the folder but not written by the setup (not copied): %s" % not_listed)

# ---- the records table from the installer script
iss = (REPO / "installer" / "RookSetup.iss").read_text(encoding="utf-8-sig")
GUIDS = {"A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906": "native", "B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B": "companion"}
records = {"native": [], "companion": []}
for line in iss.splitlines():
    m = re.match(r'Root: HKCU; Subkey: "Software\\McNeel\\Rhinoceros\\8\.0\\Plug-Ins\\([0-9A-F-]{36})(\\[^"]*)?"(.*)$', line.strip())
    if not m:
        continue
    which, rel, rest = GUIDS[m.group(1)], (m.group(2) or "").lstrip(BS), m.group(3)
    vt = re.search(r"ValueType: (\w+)", rest)
    if not vt:
        records[which].append([rel, None, "key", None]); continue          # a key made with no value
    if vt.group(1) == "none":
        continue                                                            # a value the installer deletes
    name = re.search(r'ValueName: "([^"]*)"', rest).group(1)
    data = re.search(r'ValueData: "([^"]*)"', rest).group(1)
    data = data.replace(r"{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\RookNative", "{PLUGIN_DIR}").replace(BS + "8.0" + BS, BS + "{VER}" + BS)
    records[which].append([rel, name, vt.group(1), int(data) if vt.group(1) == "dword" else data])
(HERE / "records-1.8.0.json").write_text(json.dumps({
    "what": "the values installer\\RookSetup.iss writes for Rook's two plug-in ids; {VER} and {PLUGIN_DIR} are filled in per case",
    "iss_sha256": sha(REPO / "installer" / "RookSetup.iss"), "records": records}, indent=1), encoding="utf-8")
print("records table: %d values for RookNative, %d for the companion" % (len(records["native"]), len(records["companion"])))

# ---- an independent look: does the table, filled in for 8.0, say what this profile's registry says?
off = []
for which, guid in (("native", s2env.ROOK_NATIVE), ("companion", s2env.ROOK_COMPANION)):
    live = reg.read_tree(r"Software\McNeel\Rhinoceros\8.0\Plug-Ins\%s" % guid) or {}
    for rel, name, kind, data in records[which]:
        if name is None:
            if rel not in live:
                off.append("%s: key %s is not in the registry" % (which, rel))
            continue
        want = data.replace("{VER}", "8.0").replace("{PLUGIN_DIR}", str(PLUG)) if isinstance(data, str) else data
        got = live.get(rel, {}).get(name)
        if got != [kind, want]:
            off.append("%s: %s\\%s — table %r, registry %r" % (which, rel, name, [kind, want], got))
    extra = [(rel, n) for rel, vals in live.items() for n in vals if not any(r == rel and nm == n for r, nm, _k, _d in records[which])]
    print("%s: values in this profile's registry that the installer does not write: %s" % (which, extra))
print("table against this profile's Rhino 8 records: %d disagreements %s" % (len(off), off))
