# Step 2, Task 4 — how Rhino 9 comes to know a plug-in. Run in the disposable test account only.
#   python -I run_cases.py preflight      checks, changes nothing
#   python -I run_cases.py attended       records the baselines (you answer Rhino's first-start windows), then the 3 cases from "never started"
#   python -I run_cases.py unattended     the 11 other cases, the second runs of the candidates, then puts the account back as it was found
#   python -I run_cases.py unattended background     the same, continuing after you have switched to another Windows user: first one
#                                         start of Rhino 9 without Rook at the screen and one away from it; both must be normal or no case runs
#   python -I run_cases.py finish         puts the account back as it was found (if 'unattended' was interrupted)
# Every run starts from a restored baseline. Nothing here calls Rook, loads a plug-in by path, or presses a key.
import hashlib, json, os, sys, time, traceback
from datetime import datetime, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import baseline, cases, s2env, snap  # noqa: E402

WIDE_NOISE = ("\\logs\\", "ra_cache", "\\temp\\", "\\ebwebview\\", "\\rook\\discovery\\", "\\temp\\rook\\")


def now():
    return datetime.now(timezone.utc).isoformat()


class Runner:
    def __init__(self, roots, payload, table, host, out, say=print, conditions=None):
        self.roots, self.payload, self.table, self.host, self.out, self.say = roots, Path(payload), table, host, Path(out), say
        self.conditions = conditions            # asked before and after every start: who has the screen, other accounts' Rhinos

    def _dir(self, case, run):
        d = self.out / ("%s-r%d" % (case["id"], run))
        n = 1
        while d.exists():
            n += 1
            d = self.out / ("%s-r%d.%d" % (case["id"], run, n))
        d.mkdir(parents=True)
        return d

    def run_case(self, case, run, attended=False):
        d = self._dir(case, run)
        result = {"case": case["id"], "run": run, "baseline": case["baseline"], "question": case.get("question"), "began_utc": now(),
                  "evidence": str(d), "starts": []}
        baseline.restore(self.roots, case["baseline"])
        cases.prepare(case, self.roots, self.payload, self.table)
        prepared = snap.narrow(self.roots)
        snap.save(prepared, d / "prepared.json")
        for n in (1, 2):
            before = self.conditions() if self.conditions else None
            h = self.host.start()
            obs = self.host.observe(h, attended)
            obs["closed"] = self.host.close(h)
            if self.conditions:
                obs["conditions"] = {"at_start": before, "at_end": self.conditions()}
            snap.save(obs, d / ("start%d.json" % n))
            result["starts"].append({k: obs.get(k) for k in ("pid", "ready", "native_path", "companion_path", "gh_routes", "seconds",
                                                             "stopped_watching_because", "first_seen_at_seconds", "closed", "conditions")}
                                    | {"windows": [w.get("title") for w in obs.get("windows", []) if w.get("title")]})
        after = snap.narrow(self.roots)
        snap.save(after, d / "after.json")
        result["changed_by_rhino"] = snap.compare(prepared, after)
        result["ended_utc"] = now()
        result["candidate_for_second_run"] = self.is_candidate(case, result)
        snap.save(result, d / "result.json")
        return result

    def is_candidate(self, case, result):
        """Fixed before the run: marked candidate, and on the FIRST start both plug-ins loaded from the prepared place, callbacks registered."""
        if not case.get("candidate") or not result["starts"]:
            return False
        s = result["starts"][0]
        want = str(cases.place(self.roots, case["expect_dir"])).lower()
        return bool(s["ready"] and all(p and str(p).lower().startswith(want) for p in (s["native_path"], s["companion_path"])))

    def run_all(self, case_list, second_runs, attended=False):
        done, again = [], []
        for case, run in [(c, 1) for c in case_list]:
            done.append(self._one(case, run, attended))
            if second_runs and done[-1].get("candidate_for_second_run"):
                again.append(case)
        for case in again:
            done.append(self._one(case, 2, attended))
        return done

    def _one(self, case, run, attended):
        self.say("%s  case %s, run %d (from %s)" % (time.strftime("%H:%M:%S"), case["id"], run, case["baseline"]))
        try:
            r = self.run_case(case, run, attended)
            self.say("          first start: %s   second start: %s" % tuple(_word(s) for s in r["starts"]))
            return r
        except Exception as e:                                   # one broken case must not lose the others
            self.say("          ERROR: %s" % e)
            return {"case": case["id"], "run": run, "error": "%s: %s" % (e.__class__.__name__, e), "trace": traceback.format_exc()}


def _word(s):
    if s["ready"]:
        return "both loaded, callbacks registered after %ss" % s["first_seen_at_seconds"].get("ready", "?")
    return "NOT ready (RookNative %s, companion %s; %s)" % ("loaded" if s["native_path"] else "not loaded",
                                                             "loaded" if s["companion_path"] else "not loaded", s["stopped_watching_because"])


def control_ok(obs):
    """A start with nothing of Rook prepared is a normal start when Rhino showed its main window, closed when asked,
    and no Rook module was loaded in it."""
    return bool("main window" in obs.get("first_seen_at_seconds", {}) and obs.get("closed") == "closed"
                and not obs.get("native_path") and not obs.get("companion_path"))


def background_check(roots, host, session, patience=600, sleep=time.sleep, say=print):
    """Before a run that continues after the person has switched to another Windows user: Rhino 9 without Rook is started
    once while this sign-in has the screen and once after it has left it. Both must be normal starts; otherwise a case
    that does not load Rook could not be told from a Rhino that does not start properly away from the screen.
    Returns (ok, record)."""
    def control(when):
        baseline.restore(roots, "B1")
        before = session()
        h = host.start()
        obs = host.observe(h, False)
        obs["closed"] = host.close(h)
        return {"when": when, "session_at_start": before, "session_at_end": session(), "normal_start": control_ok(obs),
                "rook_loaded": bool(obs.get("native_path") or obs.get("companion_path")),
                "windows": [w.get("title") for w in obs.get("windows", []) if w.get("title")]} | {
                k: obs.get(k) for k in ("pid", "seconds", "stopped_watching_because", "first_seen_at_seconds", "closed")}

    rec = {"began_utc": now(), "controls": [], "verdict": None}
    say("Control start 1 of 2: Rhino 9 without Rook, while you are here. It starts and closes by itself (about a minute and a half).")
    rec["controls"].append(control("at the screen"))
    if not rec["controls"][0]["normal_start"]:
        rec["verdict"] = "Rhino 9 without Rook did not start and close normally even at the screen"
        return False, rec
    say("\n>>> NOW SWITCH USER to your own account (Start, your picture, Switch user). Do not sign out here. <<<")
    say("    Locking the screen is not enough. Waiting up to %d minutes for this sign-in to leave the screen." % (patience // 60))
    waited = 0
    while session() != "disconnected":
        if waited >= patience:
            rec["verdict"] = "this sign-in never left the screen in %d s. For a run at the screen, leave out 'background'" % patience
            return False, rec
        sleep(2); waited += 2
    rec["left_the_screen_after_seconds"] = waited
    sleep(15)                                                   # let the switch settle before anything is started
    c = control("away from the screen")
    rec["controls"].append(c)
    if c["session_at_start"] != "disconnected" or c["session_at_end"] != "disconnected":
        rec["verdict"] = "someone came back to this sign-in during the second control, so it shows nothing about a run away from the screen"
        return False, rec
    if not c["normal_start"]:
        rec["verdict"] = "Rhino 9 without Rook did not start and close normally away from the screen (%s; closing: %s)" % (
            c["stopped_watching_because"], c["closed"])
        return False, rec
    rec["verdict"] = "Rhino 9 without Rook starts and closes normally away from the screen"
    return True, rec


# ---------------------------------------------------------------- the real thing

def _payload():
    p = s2env.STEP2 / "payload" / "1.8.0"
    man = json.loads((p / "payload-manifest.json").read_text(encoding="utf-8"))
    bad = []
    for rel, sha in man["files"].items():
        f = p / "files" / rel
        if not f.exists() or hashlib.sha256(f.read_bytes()).hexdigest() != sha:
            bad.append(rel)
    extra = [str(f.relative_to(p / "files")) for f in (p / "files").rglob("*") if f.is_file() and str(f.relative_to(p / "files")) not in man["files"]]
    return p, man, bad + extra


def _setup(need_account=True):
    import observe
    sys.stdout.reconfigure(encoding="utf-8")
    roots = s2env.real_roots()
    problems = []
    if need_account:
        try:
            s2env.require_disposable(roots, "Task 4")
        except s2env.NotDisposable as e:
            problems.append(str(e))
    exe, ver = observe.rhino_exe("9.0")
    if not exe:
        problems.append("Rhino 9: " + ver)
    mine, others = observe.split_mine(observe.rhino_processes(), observe.own_session(), os.environ.get("USERNAME", ""))
    if mine:
        problems.append("Rhino is running in this account (process ids %s). Close it first." % ", ".join(mine))
    payload, man, bad = _payload()
    if bad:
        problems.append("the payload does not match its manifest: %s" % bad[:5])
    table = json.loads((HERE / "records-1.8.0.json").read_text(encoding="utf-8"))["records"]
    doc = json.loads((HERE / "cases.json").read_text(encoding="utf-8"))
    out = s2env.STEP2 / "evidence" / "task4" / os.environ.get("USERNAME", "unknown").lower()
    return {"roots": roots, "exe": exe, "rhino": ver, "payload": payload, "payload_files": len(man["files"]), "table": table,
            "cases": doc["cases"], "out": out, "problems": problems, "observe": observe, "other_rhino": others}


def _stop_if(problems):
    if problems:
        print("\nNOT STARTED. Nothing was changed.")
        for p in problems:
            print("  - " + p)
        sys.exit(2)


def preflight():
    s = _setup()
    print("user: %s    Rhino 9: %s (%s)" % (os.environ.get("USERNAME"), s["exe"], s["rhino"]))
    print("payload: %d files, hashes checked    cases: %d    evidence: %s" % (s["payload_files"], len(s["cases"]), s["out"]))
    print("baselines kept in: %s   (found: %s, B0: %s, B1: %s)" % tuple([s["roots"].store] + [baseline.recorded(s["roots"], n) for n in ("found", "B0", "B1")]))
    print("this sign-in: %s    Rhino running in other accounts: %s (allowed; recorded with every start)" % (
        s["observe"].session_state(), ", ".join(s["other_rhino"]) or "none"))
    _stop_if(s["problems"])
    print("\nPreflight passed. Nothing was changed.")


def _inside_managed(roots, diffs):
    """The differences of a wide comparison that lie in the places a baseline records and restores."""
    m = s2env.managed(roots)
    dirs = [str(d).lower() + "\\" for d in m["dirs"]]
    keys = [k.lower()[len(roots.reg) + 1:] for k in m["reg"]]
    out = []
    for x in diffs:
        low = x.lower()
        if low.startswith("file "):
            path = low.split(": ", 1)[1]
            if any((path + "\\").startswith(d) or path.startswith(d) for d in dirs):
                out.append(x)
        else:
            key = low.split(": ", 1)[1] if low.startswith("key ") else low[len("values changed in "):].rsplit(": ", 1)[0]
            if any(key == k or key.startswith(k + "\\") for k in keys):
                out.append(x)
    return out


def attended():
    s = _setup(); _stop_if(s["problems"])
    roots, out, ob = s["roots"], s["out"], s["observe"]
    out.mkdir(parents=True, exist_ok=True)
    host = ob.RhinoHost(roots, s["exe"])
    if not baseline.recorded(roots, "found"):
        snap.save(snap.wide(roots), out / "found-wide.json"); snap.save(snap.narrow(roots), out / "found-narrow.json")
        baseline.record(roots, "found")
        print("Recorded the account as found (it is put back at the end of the unattended part).")
    baseline.clear_managed(roots)
    baseline.record(roots, "B0")
    w0 = snap.wide(roots); snap.save(w0, out / "B0-wide.json")
    print("\nRhino 9 now starts as if for the first time in this account, with nothing of Rook present.")
    print("Answer whatever it asks (licence, sign-in, anything else) as you normally would.")
    print(">>> When Rhino is open and idle, CLOSE IT yourself. <<<")
    h = host.start()
    seen = host.wait_until_closed_by_person(h)
    w1 = snap.wide(roots); snap.save(w1, out / "B1-wide.json")
    baseline.record(roots, "B1")
    first = snap.compare_wide(w0, w1)
    snap.save({"rhino": s["rhino"], "windows_seen": seen, "created_or_changed_by_the_first_start": first,
               "of_which_outside_the_managed_places": [x for x in first if x not in _inside_managed(roots, first)]}, out / "first-start.json")
    print("First start recorded: %d differences, %d outside the places a baseline restores." % (len(first), len(first) - len(_inside_managed(roots, first))))
    for name, want in (("B0", w0), ("B1", w1)):
        baseline.restore(roots, name)
        left = _inside_managed(roots, snap.compare_wide(want, snap.wide(roots), ignore=WIDE_NOISE))
        snap.save({"baseline": name, "differences_after_restore_inside_managed_places": left}, out / ("restore-check-%s.json" % name))
        if left:
            print("\nSTOP: restoring %s does not bring back what was recorded (%d differences, see restore-check-%s.json)." % (name, len(left), name))
            print("No case was run. Run:  python -I run_cases.py finish")
            sys.exit(3)
    print("Restoring B0 and B1 gives back what was recorded.\n")
    todo = [c for c in s["cases"] if c["part"] == "attended"]
    print("Now %d cases from 'never started'. Rhino starts and closes by itself; if it shows a window, answer it as you normally would." % len(todo))
    done = Runner(roots, s["payload"], s["table"], host, out, conditions=ob.conditions).run_all(todo, second_runs=True, attended=True)
    snap.save(done, out / "summary-attended.json")
    baseline.restore(roots, "B1")
    print("\nAttended part done. When you step away, run:  python -I %s unattended" % Path(__file__).name)


def unattended(background=False):
    s = _setup(); _stop_if(s["problems"] + ([] if all(baseline.recorded(s["roots"], n) for n in ("found", "B0", "B1")) else ["run the attended part first"]))
    roots, out, ob = s["roots"], s["out"], s["observe"]
    host = ob.RhinoHost(roots, s["exe"])
    todo = [c for c in s["cases"] if c["part"] == "unattended"]
    done, stopped = [], None
    try:
        if background:
            ok, rec = background_check(roots, host, ob.session_state)
            snap.save(rec, out / "background-check.json")
            stopped = None if ok else rec["verdict"]
        if not stopped:
            print("%d cases, then a second run of each candidate. Rhino 9 starts and closes by itself; leave it alone." % len(todo))
            done = Runner(roots, s["payload"], s["table"], host, out, conditions=ob.conditions).run_all(todo, second_runs=True)
            snap.save(done, out / "summary-unattended.json")
    finally:
        baseline.restore(roots, "found")
        same = snap.compare(json.loads((out / "found-narrow.json").read_text(encoding="utf-8")), snap.narrow(roots))
        snap.save({"put_back_as_found": not same, "differences": same}, out / "put-back.json")
        print("\nThe account is put back as it was found%s." % ("" if not same else " — EXCEPT %d differences, see put-back.json" % len(same)))
    if stopped:
        print("\nSTOP: no case was run. %s. See background-check.json in %s" % (stopped, out))
        sys.exit(4)
    print("Done: %d runs, %d with an error. Evidence: %s" % (len(done), sum(1 for d in done if "error" in d), out))


def finish():
    s = _setup(); _stop_if([p for p in s["problems"]])
    baseline.restore(s["roots"], "found")
    print("The account is put back as it was found.")


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) > 1 else ""
    extra = sys.argv[2:]
    if cmd not in ("preflight", "attended", "unattended", "finish") or (extra and (cmd, extra) != ("unattended", ["background"])):
        print("usage: run_cases.py preflight | attended | unattended [background] | finish"); sys.exit(2)
    if cmd == "unattended":
        unattended(background=bool(extra))
    else:
        {"preflight": preflight, "attended": attended, "finish": finish}[cmd]()
