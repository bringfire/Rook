# Step 2 — shows that test_tools.py can fail: breaks one rule at a time in a copy of the tools and requires the tests to report it.
#   python -I mutate_tools.py
import shutil, subprocess, sys, tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
MUTATIONS = [
    ("the comparison ignores write times", "snap.py", "            elif fa[rel][1] != fb[rel][1]:", "            elif False:"),
    ("the comparison ignores registry values", "snap.py", "                    if va.get(name) != vb.get(name):", "                    if False:"),
    ("records under other ids are not looked at", "snap.py", "if tree and (sub.lower() in s2env.IDS or _names_rook(tree)):", "if tree and sub.lower() in s2env.IDS:"),
    ("restore does not remove what is there before copying back", "baseline.py", "        _rmtree(Path(e[\"dir\"]))\n        if e[\"present\"]:", "        if e[\"present\"] and not Path(e[\"dir\"]).exists():"),
    ("restore leaves the registry key as it is", "baseline.py", "        reg.delete_tree(e[\"key\"])\n        if e[\"present\"]:", "        if e[\"present\"]:"),
    ("the disposable-profile rule lets anyone through", "s2env.py", "    if roots.test and \"RookStep2Test\" in roots.reg:", "    if True:"),
    ("a run does not start from its baseline", "run_cases.py", "        baseline.restore(self.roots, case[\"baseline\"])\n        cases.prepare", "        cases.prepare"),
    ("every marked case gets a second run", "run_cases.py", "        return bool(s[\"ready\"] and all(", "        return bool(True or all("),
    ("a broken case stops the run", "run_cases.py", "        except Exception as e:                                   # one broken case must not lose the others", "        except KeyboardInterrupt as e:"),
    ("Rhino 9 gets the net48 and net7.0 builds too", "cases.py", "NOT_FOR_RHINO9 = (\"net48\", \"net7.0\")", "NOT_FOR_RHINO9 = ()"),
    ("LoadProtection is written whatever the case says", "cases.py", "                if load_protection == \"absent\":\n                    continue", "                if False:\n                    continue"),
    ("version 8 is written into Rhino 9's records", "cases.py", "data.replace(\"{VER}\", ver)", "data.replace(\"{VER}\", \"8.0\")"),
    ("every difference counts as inside the managed places", "run_cases.py", "            if any(key == k or key.startswith(k + \"\\\\\") for k in keys):", "            if True:"),
    ("a host that does not close is not recorded", "run_cases.py", "            obs[\"closed\"] = self.host.close(h)", "            self.host.close(h); obs[\"closed\"] = \"closed\""),
    ("a control start without a main window counts as normal", "run_cases.py", "    return bool(\"main window\" in obs.get(\"first_seen_at_seconds\", {}) and ", "    return bool("),
    ("a control start that did not close counts as normal", "run_cases.py", " and obs.get(\"closed\") == \"closed\"\n", " and True\n"),
    ("a control start in which Rook loaded counts as normal", "run_cases.py", "                and not obs.get(\"native_path\") and not obs.get(\"companion_path\"))", "                )"),
    ("the second control runs although this sign-in never left the screen", "run_cases.py", "    while session() != \"disconnected\":", "    while False:"),
    ("a second control with someone back at the screen counts", "run_cases.py", "    if c[\"session_at_start\"] != \"disconnected\" or c[\"session_at_end\"] != \"disconnected\":", "    if False:"),
    ("a control does not start from the baseline without Rook", "run_cases.py", "        baseline.restore(roots, \"B1\")\n        before = session()", "        before = session()"),
    ("the conditions of a start are not recorded", "run_cases.py", "            if self.conditions:\n                obs[\"conditions\"]", "            if False:\n                obs[\"conditions\"]"),
    ("a Rhino under this user in another sign-in is not counted as mine", "observe.py", " or p[\"user\"].lower().split(\"\\\\\")[-1] == own_user.lower()]", "]"),
    ("a Rhino of another account stops the run", "observe.py", "    return mine, [p[\"pid\"] for p in procs if p[\"pid\"] not in mine]", "    return [p[\"pid\"] for p in procs], []"),
]

sys.stdout.reconfigure(encoding="utf-8")
caught = 0
for what, file, old, new in MUTATIONS:
    tmp = Path(tempfile.mkdtemp(prefix="s2m-"))
    for f in HERE.glob("*.py"):
        shutil.copy2(f, tmp / f.name)
    shutil.copy2(HERE / "cases.json", tmp / "cases.json")
    src = (tmp / file).read_text(encoding="utf-8")
    if src.count(old) != 1:
        print("NOT APPLIED (%d places): %s" % (src.count(old), what)); shutil.rmtree(tmp, ignore_errors=True); continue
    (tmp / file).write_text(src.replace(old, new), encoding="utf-8")
    r = subprocess.run([sys.executable, "-I", str(tmp / "test_tools.py")], capture_output=True, text=True, cwd=tmp)
    failed = r.returncode != 0
    caught += failed
    last = [line for line in r.stderr.splitlines() if line.startswith(("FAILED", "OK"))]
    print("%-8s %s   [%s]" % ("caught" if failed else "MISSED", what, last[-1] if last else "no result line"))
    shutil.rmtree(tmp, ignore_errors=True)
print("broken rules caught: %d of %d" % (caught, len(MUTATIONS)))
sys.exit(0 if caught == len(MUTATIONS) else 1)
