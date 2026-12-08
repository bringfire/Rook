# Step 2 — tests of the measurement tools on a throwaway folder tree and a throwaway registry key.
#   python -I test_tools.py            (run from this folder)
# Each test names the wrong outcome it would catch.
import json, os, shutil, sys, tempfile, time, unittest, winreg
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import s2env, reg, snap, baseline, cases, run_cases, observe  # noqa: E402

TEST_REG = r"Software\RookStep2Test\p%d" % os.getpid()


def make_roots(tmp):
    r = s2env.Roots(
        reg=TEST_REG + r"\Rhinoceros", reg_hklm=None,
        appdata=tmp / "roaming" / "McNeel" / "Rhinoceros", localappdata=tmp / "local" / "McNeel" / "Rhinoceros",
        programdata=tmp / "programdata" / "McNeel", rook_local=tmp / "local" / "Rook", rook_roaming=tmp / "roaming" / "Rook",
        temp_rook=tmp / "temp" / "rook", store=tmp / "store", test=True)
    for d in (r.appdata, r.localappdata, r.rook_local, r.temp_rook, r.store):
        d.mkdir(parents=True, exist_ok=True)
    return r


def make_payload(tmp):
    p = tmp / "payload"
    for rel, data in {"RookNative.rhp": b"native", "TKernel.dll": b"occt", "net8.0/Rook.rhp": b"companion8",
                      "net8.0/Rook.deps.json": b"{}", "net48/Rook.rhp": b"companion48", "net7.0/Rook.rhp": b"companion7",
                      "ffmpeg/ffmpeg.exe": b"ff", "notices/occt/LICENSE.txt": b"lic"}.items():
        f = p / "files" / rel
        f.parent.mkdir(parents=True, exist_ok=True)
        f.write_bytes(data)
    (p / "package-markers").mkdir()
    (p / "package-markers" / "manifest.txt").write_text("1.8.0")
    (p / "package-markers" / "manifest.yml").write_text("name: Rook\nversion: 1.8.0\n")
    return p


TABLE = {
    "native": [["", "Name", "string", "RookNative"], ["", "RegPath", "string", r"\\HKEY_CURRENT_USER\Software\McNeel\Rhinoceros\{VER}\Plug-Ins\A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906"],
               ["", "LoadMode", "dword", 1], ["PlugIn", "FileName", "string", r"{PLUGIN_DIR}\RookNative.rhp"], ["CommandList", "AIGumball", "string", "2;AIGumball"]],
    "companion": [["", "Name", "string", "Rook"], ["", "LoadMode", "dword", 2], ["", "LoadProtection", "dword", 1],
                  ["PlugIn", "FileName", "string", r"{PLUGIN_DIR}\net8.0\Rook.rhp"]],
}


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="s2t-"))
        self.roots = make_roots(self.tmp)
        self.payload = make_payload(self.tmp)

    def tearDown(self):
        reg.delete_tree(TEST_REG)
        shutil.rmtree(self.tmp, ignore_errors=True)

    def seed(self):
        r = self.roots
        (r.appdata / "9.0" / "settings").mkdir(parents=True)
        (r.appdata / "9.0" / "settings" / "settings-Scheme__Default.xml").write_text("<a/>\n<v>%s</v>\n" % s2env.ROOK_NATIVE)
        (r.appdata / "8.0" / "Plug-ins" / "RookNative").mkdir(parents=True)
        (r.appdata / "8.0" / "Plug-ins" / "RookNative" / "RookNative.rhp").write_bytes(b"native")
        reg.set_value(r.reg + r"\9.0\Plug-Ins\%s\PlugIn" % s2env.ROOK_NATIVE, "FileName", "string", r"C:\x\RookNative.rhp")
        reg.set_value(r.reg + r"\9.0\Global Options", "Something", "dword", 3)
        reg.set_value(r.reg + r"\8.0\Plug-Ins\%s" % s2env.ROOK_NATIVE.upper(), "Name", "string", "RookNative")


class SnapshotTests(Base):
    def diff(self, change):
        self.seed()
        a = snap.narrow(self.roots)
        change()
        return snap.compare(a, snap.narrow(self.roots))

    def test_nothing_changed_gives_no_difference(self):
        self.assertEqual(self.diff(lambda: None), [])

    def test_one_byte_changed_is_named(self):
        f = self.roots.appdata / "8.0" / "Plug-ins" / "RookNative" / "RookNative.rhp"
        d = self.diff(lambda: f.write_bytes(b"nativf"))
        self.assertEqual(len(d), 1); self.assertIn("RookNative.rhp", d[0]); self.assertIn("content", d[0])

    def test_file_added_is_named(self):
        d = self.diff(lambda: (self.roots.appdata / "8.0" / "Plug-ins" / "RookNative" / "new.dll").write_bytes(b"x"))
        self.assertEqual(len(d), 1); self.assertIn("added", d[0])

    def test_file_rewritten_identically_is_named(self):
        f = self.roots.appdata / "8.0" / "Plug-ins" / "RookNative" / "RookNative.rhp"

        def rewrite():
            f.unlink(); f.write_bytes(b"native"); os.utime(f, ns=(time.time_ns() + 5_000_000_000,) * 2)
        d = self.diff(rewrite)
        self.assertEqual(len(d), 1); self.assertIn("written again", d[0])

    def test_registry_value_changed_is_named(self):
        d = self.diff(lambda: reg.set_value(self.roots.reg + r"\9.0\Plug-Ins\%s\PlugIn" % s2env.ROOK_NATIVE, "FileName", "string", r"C:\y\RookNative.rhp"))
        self.assertEqual(len(d), 1); self.assertIn("FileName", d[0])

    def test_scheme_record_added_is_named(self):
        d = self.diff(lambda: reg.set_value(self.roots.reg + r"\9.0\Scheme: Default\Plug-ins\%s\p" % s2env.ROOK_COMPANION, "1033", "string", "Rook Chat"))
        self.assertEqual(len(d), 1); self.assertIn("scheme: default", d[0].lower())

    def test_record_under_another_id_that_names_rook_is_seen(self):
        d = self.diff(lambda: reg.set_value(self.roots.reg + r"\8.0\Plug-Ins\11111111-2222-3333-4444-555555555555\PlugIn", "FileName", "string", r"C:\z\Rook.rhp"))
        self.assertEqual(len(d), 1)

    def test_settings_line_naming_an_id_is_seen(self):
        f = self.roots.appdata / "9.0" / "settings" / "settings-Scheme__Default.xml"
        d = self.diff(lambda: f.write_text("<a/>\n<v>%s</v>\n<v>%s</v>\n" % (s2env.ROOK_NATIVE, s2env.ROOK_COMPANION)))
        self.assertTrue(any("settings" in x for x in d))

    def test_allow_list_separates_inside_from_outside(self):
        self.seed()
        a = snap.narrow(self.roots)
        (self.roots.appdata / "9.0" / "Plug-ins" / "RookNative").mkdir(parents=True)
        (self.roots.appdata / "9.0" / "Plug-ins" / "RookNative" / "a.dll").write_bytes(b"1")
        (self.roots.appdata / "8.0" / "Plug-ins" / "RookNative" / "b.dll").write_bytes(b"1")
        d = snap.compare(a, snap.narrow(self.roots))
        inside, outside = snap.split_allowed(d, ["files|rhino9-ordinary|"])
        self.assertEqual(len(inside), 1); self.assertEqual(len(outside), 1); self.assertIn("b.dll", outside[0])

    def test_wide_listing_sees_a_new_file_and_a_new_key_anywhere(self):
        self.seed()
        a = snap.wide(self.roots)
        (self.roots.localappdata / "9.0").mkdir(parents=True); (self.roots.localappdata / "9.0" / "cache.bin").write_bytes(b"1")
        reg.set_value(self.roots.reg + r"\9.0\Scheme: Default\Window", "x", "dword", 1)
        d = snap.compare_wide(a, snap.wide(self.roots))
        self.assertTrue(any(x.startswith("file added") and x.endswith("cache.bin") for x in d), d)
        self.assertTrue(any(x.startswith("key added") and x.endswith("Window") for x in d), d)
        self.assertEqual(len(d), 4)       # the new folder and the new parent key are listed too


class BaselineTests(Base):
    def test_restore_brings_back_exactly_what_was_recorded(self):
        self.seed()
        before_n, before_w = snap.narrow(self.roots), snap.wide(self.roots)
        baseline.record(self.roots, "B1")
        r = self.roots
        shutil.rmtree(r.appdata / "9.0")
        (r.appdata / "packages" / "9.0" / "Rook").mkdir(parents=True); (r.appdata / "packages" / "9.0" / "Rook" / "manifest.txt").write_text("1.8.0")
        (r.appdata / "8.0" / "Plug-ins" / "RookNative" / "extra.dll").write_bytes(b"1")
        reg.delete_tree(r.reg + r"\9.0")
        reg.set_value(r.reg + r"\9.0\Plug-Ins\%s" % s2env.ROOK_COMPANION, "Name", "string", "Rook")
        reg.set_value(r.reg + r"\8.0\Plug-Ins\%s" % s2env.ROOK_COMPANION, "Name", "string", "Rook")
        baseline.restore(self.roots, "B1")
        self.assertEqual(snap.compare(before_n, snap.narrow(self.roots)), [])
        self.assertEqual(snap.compare_wide(before_w, snap.wide(self.roots)), [])

    def test_restore_of_never_started_leaves_nothing(self):
        baseline.clear_managed(self.roots)
        baseline.record(self.roots, "B0")
        self.seed()
        baseline.restore(self.roots, "B0")
        self.assertFalse((self.roots.appdata / "9.0").exists())
        self.assertFalse(reg.exists(self.roots.reg + r"\9.0"))
        self.assertFalse(reg.exists(self.roots.reg + r"\8.0\Plug-Ins\%s" % s2env.ROOK_NATIVE))

    def test_restore_does_not_touch_what_is_not_managed(self):
        self.seed()
        reg.set_value(self.roots.reg + r"\8.0\Global Options", "Keep", "dword", 7)
        (self.roots.appdata / "8.0" / "settings").mkdir(parents=True); (self.roots.appdata / "8.0" / "settings" / "s.xml").write_text("keep")
        baseline.clear_managed(self.roots); baseline.record(self.roots, "B0"); baseline.restore(self.roots, "B0")
        self.assertEqual(reg.read_tree(self.roots.reg + r"\8.0\Global Options")[""]["Keep"], ["dword", 7])
        self.assertTrue((self.roots.appdata / "8.0" / "settings" / "s.xml").exists())

    def test_restore_twice_after_an_interrupted_restore_ends_the_same(self):
        self.seed(); before = snap.narrow(self.roots); baseline.record(self.roots, "B1")
        shutil.rmtree(self.roots.appdata / "9.0")          # as if a restore stopped after deleting
        baseline.restore(self.roots, "B1"); baseline.restore(self.roots, "B1")
        self.assertEqual(snap.compare(before, snap.narrow(self.roots)), [])

    def test_refuses_outside_a_disposable_profile(self):
        real = s2env.Roots(**{**self.roots.__dict__, "test": False})
        old = os.environ.get("USERNAME")
        os.environ["USERNAME"] = "bring"
        try:
            with self.assertRaises(s2env.NotDisposable):
                baseline.restore(real, "B1")
            with self.assertRaises(s2env.NotDisposable):
                baseline.clear_managed(real)
            with self.assertRaises(s2env.NotDisposable):
                cases.prepare({"id": "x", "steps": []}, real, self.payload, TABLE)
        finally:
            os.environ["USERNAME"] = old

    def test_a_record_without_its_store_is_refused_before_anything_is_deleted(self):
        self.seed()
        with self.assertRaises(FileNotFoundError):
            baseline.restore(self.roots, "nope")
        self.assertTrue((self.roots.appdata / "9.0").exists())


class CaseTests(Base):
    def prep(self, steps):
        cases.prepare({"id": "t", "steps": steps}, self.roots, self.payload, TABLE)

    def fn(self, ver, pid):
        return reg.read_tree(self.roots.reg + r"\%s\Plug-Ins\%s" % (ver, pid))

    def test_ordinary_folder_gets_the_rhino9_subset_only(self):
        self.prep([{"files": "ordinary9"}])
        d = self.roots.appdata / "9.0" / "Plug-ins" / "RookNative"
        self.assertTrue((d / "RookNative.rhp").exists() and (d / "net8.0" / "Rook.rhp").exists() and (d / "ffmpeg" / "ffmpeg.exe").exists())
        self.assertFalse((d / "net48").exists() or (d / "net7.0").exists())
        self.assertFalse(reg.exists(self.roots.reg + r"\9.0"))

    def test_package_folder_has_markers_and_no_records(self):
        self.prep([{"files": "package9"}])
        p = self.roots.appdata / "packages" / "9.0" / "Rook"
        self.assertEqual((p / "manifest.txt").read_text(), "1.8.0")
        self.assertTrue((p / "1.8.0" / "manifest.yml").exists() and (p / "1.8.0" / "net8.0" / "Rook.rhp").exists())
        self.assertFalse(reg.exists(self.roots.reg + r"\9.0"))

    def test_records_point_at_the_prepared_copy_with_version_9(self):
        self.prep([{"files": "ordinary9"}, {"records9": {"ids": ["native", "companion"], "target": "ordinary9"}}])
        d = str(self.roots.appdata / "9.0" / "Plug-ins" / "RookNative")
        n, c = self.fn("9.0", s2env.ROOK_NATIVE), self.fn("9.0", s2env.ROOK_COMPANION)
        self.assertEqual(n["PlugIn"]["FileName"], ["string", d + r"\RookNative.rhp"])
        self.assertEqual(c["PlugIn"]["FileName"], ["string", d + r"\net8.0\Rook.rhp"])
        self.assertIn(r"\9.0\Plug-Ins", n[""]["RegPath"][1])
        self.assertEqual(c[""]["LoadProtection"], ["dword", 1])
        self.assertTrue(Path(n["PlugIn"]["FileName"][1]).exists())

    def test_one_record_only(self):
        self.prep([{"files": "ordinary9"}, {"records9": {"ids": ["companion"], "target": "ordinary9"}}])
        self.assertIsNone(self.fn("9.0", s2env.ROOK_NATIVE)); self.assertIsNotNone(self.fn("9.0", s2env.ROOK_COMPANION))

    def test_load_protection_absent_and_zero(self):
        self.prep([{"records9": {"ids": ["companion"], "target": "ordinary9", "load_protection": "absent"}}])
        self.assertNotIn("LoadProtection", self.fn("9.0", s2env.ROOK_COMPANION)[""])
        self.prep([{"records9": {"ids": ["companion"], "target": "ordinary9", "load_protection": 0}}])
        self.assertEqual(self.fn("9.0", s2env.ROOK_COMPANION)[""]["LoadProtection"], ["dword", 0])

    def test_stale_record_names_a_file_that_is_not_there(self):
        self.prep([{"files": "ordinary9"}, {"records9": {"ids": ["native", "companion"], "target": "missing"}}])
        self.assertFalse(Path(self.fn("9.0", s2env.ROOK_NATIVE)["PlugIn"]["FileName"][1]).exists())

    def test_rhino8_state_is_the_full_layout_with_version_8_records(self):
        self.prep([{"files": "rhino8"}, {"records8": {}}])
        d = self.roots.appdata / "8.0" / "Plug-ins" / "RookNative"
        self.assertTrue((d / "net48" / "Rook.rhp").exists() and (d / "net7.0" / "Rook.rhp").exists())
        self.assertIn(r"\8.0\Plug-Ins", self.fn("8.0", s2env.ROOK_NATIVE)[""]["RegPath"][1])
        self.assertFalse(reg.exists(self.roots.reg + r"\9.0"))

    def test_every_case_in_the_case_file_prepares_on_a_clean_tree(self):
        doc = json.loads((HERE / "cases.json").read_text(encoding="utf-8"))
        ids = [c["id"] for c in doc["cases"]]
        self.assertEqual(len(ids), len(set(ids)))
        for c in doc["cases"]:
            baseline.clear_managed(self.roots)
            cases.prepare(c, self.roots, self.payload, TABLE)
            self.assertIn(c["baseline"], ("B0", "B1")); self.assertIn(c["part"], ("attended", "unattended"))
            if c["baseline"] == "B0":
                self.assertEqual(c["part"], "attended", c["id"])


class FakeHost:
    """Stands in for Rhino: 'ready' on a start if the prepared state has both records pointing at existing files."""
    def __init__(self, roots, never_closes=(), no_main_window=()):
        self.roots, self.starts, self.never_closes, self.killed, self.log = roots, 0, set(never_closes), [], []
        self.no_main_window = set(no_main_window)

    def start(self):
        self.starts += 1; self.log.append("start"); return {"pid": 1000 + self.starts}

    def observe(self, h, attended):
        self.log.append("observe")
        def loaded(pid):
            t = reg.read_tree(self.roots.reg + r"\9.0\Plug-Ins\%s" % pid)
            f = t["PlugIn"]["FileName"][1] if t else None
            return f if f and Path(f).exists() else None
        n, c = loaded(s2env.ROOK_NATIVE), loaded(s2env.ROOK_COMPANION)
        marks = {} if h["pid"] in self.no_main_window else {"main window": 0.5}
        if n and c:
            marks["ready"] = 1.0
        return {"ready": bool(n and c), "native_path": n, "companion_path": c, "gh_routes": 3 if n and c else 0, "windows": [], "seconds": 1.0,
                "stopped_watching_because": "ready" if n and c else "deadline", "first_seen_at_seconds": marks}

    def close(self, h):
        self.log.append("close")
        if h["pid"] in self.never_closes:
            self.killed.append(h["pid"]); return "ended by the runner"
        return "closed"


class ManagedPlacesTests(Base):
    def test_only_differences_in_managed_places_count_against_a_restore(self):
        r = self.roots
        d = ["file added: %s" % (r.appdata / "9.0" / "settings" / "x.xml"), "file added: %s" % (r.programdata / "Rhinoceros" / "9.0" / "License Manager" / "l.lic"),
             "file added: %s" % (r.appdata / "8.0" / "settings" / "y.xml"), r"key added: 9.0\Scheme: Default", r"key added: 8.0\Global Options",
             r"values changed in 9.0\Global Options: a, b", r"key added: 8.0\Plug-Ins\%s\PlugIn" % s2env.ROOK_NATIVE, r"key added: 6.0\x9.0"]
        inside = run_cases._inside_managed(r, d)
        self.assertEqual(inside, [d[0], d[3], d[5], d[6]])


class WithBaselines(Base):
    def setUp(self):
        super().setUp()
        baseline.clear_managed(self.roots); baseline.record(self.roots, "B0")
        (self.roots.appdata / "9.0").mkdir(parents=True); reg.set_value(self.roots.reg + r"\9.0\Global Options", "x", "dword", 1)
        baseline.record(self.roots, "B1")
        self.out = self.tmp / "evidence"
        self.good = {"id": "F-2@B1", "baseline": "B1", "part": "unattended", "candidate": True, "expect_dir": "ordinary9",
                     "steps": [{"files": "ordinary9"}, {"records9": {"ids": ["native", "companion"], "target": "ordinary9"}}]}
        self.bad = {"id": "F-1", "baseline": "B1", "part": "unattended", "candidate": True, "expect_dir": "ordinary9", "steps": [{"files": "ordinary9"}]}

    def runner(self, host):
        return run_cases.Runner(self.roots, self.payload, TABLE, host, self.out)


class RunnerTests(WithBaselines):
    def test_a_run_restores_prepares_and_starts_twice_without_preparing_between(self):
        h = FakeHost(self.roots); r = self.runner(h).run_case(self.good, 1)
        self.assertEqual(h.log, ["start", "observe", "close", "start", "observe", "close"])
        self.assertEqual([s["ready"] for s in r["starts"]], [True, True])
        for f in ("prepared.json", "start1.json", "start2.json", "after.json", "result.json"):
            self.assertTrue((self.out / "F-2@B1-r1" / f).exists(), f)

    def test_each_run_begins_from_its_baseline_not_from_the_previous_case(self):
        h = FakeHost(self.roots); rn = self.runner(h)
        rn.run_case(self.good, 1); r = rn.run_case(self.bad, 1)
        self.assertEqual([s["ready"] for s in r["starts"]], [False, False])   # F-2's records must be gone

    def test_only_a_case_ready_on_its_first_start_gets_a_second_run(self):
        h = FakeHost(self.roots); rn = self.runner(h)
        done = rn.run_all([self.bad, self.good], second_runs=True)
        self.assertEqual([(d["case"], d["run"]) for d in done], [("F-1", 1), ("F-2@B1", 1), ("F-2@B1", 2)])

    def test_a_case_not_marked_candidate_gets_no_second_run_even_when_ready(self):
        g = dict(self.good, candidate=False)
        done = self.runner(FakeHost(self.roots)).run_all([g], second_runs=True)
        self.assertEqual(len(done), 1)

    def test_a_host_that_does_not_close_is_ended_and_recorded(self):
        h = FakeHost(self.roots, never_closes={1001}); r = self.runner(h).run_case(self.good, 1)
        self.assertEqual(r["starts"][0]["closed"], "ended by the runner"); self.assertEqual(h.killed, [1001])

    def test_a_failing_case_does_not_stop_the_cases_after_it(self):
        broken = {"id": "X", "baseline": "B1", "part": "unattended", "candidate": False, "steps": [{"files": "no-such-layout"}]}
        done = self.runner(FakeHost(self.roots)).run_all([broken, self.good], second_runs=False)
        self.assertEqual([d["case"] for d in done], ["X", "F-2@B1"]); self.assertIn("error", done[0])

    def test_each_start_records_the_conditions_it_ran_under(self):
        seen = iter([{"session": "disconnected"}, {"session": "active"}, {"session": "active"}, {"session": "active"}])
        r = run_cases.Runner(self.roots, self.payload, TABLE, FakeHost(self.roots), self.out, conditions=lambda: next(seen)).run_case(self.good, 1)
        self.assertEqual(r["starts"][0]["conditions"], {"at_start": {"session": "disconnected"}, "at_end": {"session": "active"}})
        self.assertEqual(json.loads((self.out / "F-2@B1-r1" / "start1.json").read_text(encoding="utf-8"))["conditions"]["at_start"], {"session": "disconnected"})


class BackgroundCheckTests(WithBaselines):
    """Before a background run: Rhino 9 without Rook must start normally once at the screen and once after the sign-in has left the screen."""
    def check(self, host, states, patience=60):
        it = iter(states)
        return run_cases.background_check(self.roots, host, lambda: next(it), patience=patience, sleep=lambda s: None, say=lambda *a: None)

    # the session is asked: control 1 start, control 1 end, [waiting ...], control 2 start, control 2 end
    AWAY = ["active", "active", "active", "disconnected", "disconnected", "disconnected"]

    def test_a_normal_start_at_the_screen_and_one_away_from_it_lets_the_cases_run(self):
        h = FakeHost(self.roots); ok, rec = self.check(h, self.AWAY)
        self.assertTrue(ok, rec); self.assertEqual(h.starts, 2)
        self.assertEqual([(c["session_at_start"], c["session_at_end"], c["normal_start"]) for c in rec["controls"]],
                         [("active", "active", True), ("disconnected", "disconnected", True)])

    def test_no_main_window_away_from_the_screen_stops_the_run(self):
        ok, rec = self.check(FakeHost(self.roots, no_main_window={1002}), self.AWAY)
        self.assertFalse(ok); self.assertIn("away from the screen", rec["verdict"])

    def test_a_rhino_that_does_not_close_away_from_the_screen_stops_the_run(self):
        ok, rec = self.check(FakeHost(self.roots, never_closes={1002}), self.AWAY)
        self.assertFalse(ok); self.assertFalse(rec["controls"][1]["normal_start"])

    def test_a_start_that_is_not_normal_even_at_the_screen_stops_before_anyone_switches(self):
        h = FakeHost(self.roots, no_main_window={1001}); ok, rec = self.check(h, self.AWAY)
        self.assertFalse(ok); self.assertEqual(h.starts, 1); self.assertIn("at the screen", rec["verdict"])

    def test_if_the_sign_in_never_leaves_the_screen_no_second_control_is_run(self):
        h = FakeHost(self.roots); ok, rec = self.check(h, ["active"] * 50, patience=20)
        self.assertFalse(ok); self.assertEqual(h.starts, 1); self.assertIn("never left the screen", rec["verdict"])

    def test_someone_back_at_the_screen_during_the_second_control_does_not_count(self):
        ok, rec = self.check(FakeHost(self.roots), ["active", "active", "disconnected", "disconnected", "active"])
        self.assertFalse(ok); self.assertIn("came back", rec["verdict"])

    def test_the_controls_run_from_b1_with_nothing_of_rook_even_after_a_case(self):
        h = FakeHost(self.roots); self.runner(h).run_case(self.good, 1)      # leaves Rook's records and files behind
        ok, rec = self.check(h, self.AWAY)
        self.assertTrue(ok, rec); self.assertEqual([c["rook_loaded"] for c in rec["controls"]], [False, False])

    def test_a_control_in_which_rook_loaded_is_not_a_control(self):
        obs = {"first_seen_at_seconds": {"main window": 1.0}, "closed": "closed", "native_path": r"C:\x\RookNative.rhp"}
        self.assertFalse(run_cases.control_ok(obs))
        self.assertTrue(run_cases.control_ok(dict(obs, native_path=None)))


class RhinoProcessTests(unittest.TestCase):
    """A Rhino in this account stops the run; a Rhino in another account is allowed and recorded."""
    LIST = ('"Rhino.exe","4120","Console","1","512,000 K","Running","DESK\\rook-testing-user","0:00:09","Untitled - Rhino 9, WIP"\n'
            '"Rhino.exe","7788","Console","3","800,100 K","Unknown","N/A","0:10:00","N/A"\n'
            '"Rhino.exe","9001","Services","0","100 K","Unknown","DESK\\Rook-Testing-User","0:00:01","N/A"\n'
            'INFO: No tasks are running which match the specified criteria.\n')

    def test_the_list_is_read_with_commas_inside_a_title(self):
        self.assertEqual(observe.parse_tasklist(self.LIST), [{"pid": "4120", "session": "1", "user": "DESK\\rook-testing-user"},
                                                               {"pid": "7788", "session": "3", "user": "N/A"},
                                                               {"pid": "9001", "session": "0", "user": "DESK\\Rook-Testing-User"}])

    def test_same_session_or_same_user_is_mine_everything_else_is_another_accounts(self):
        mine, others = observe.split_mine(observe.parse_tasklist(self.LIST), own_session="1", own_user="rook-testing-user")
        self.assertEqual((mine, others), (["4120", "9001"], ["7788"]))

    def test_seen_from_the_other_account_the_same_list_splits_the_other_way(self):
        mine, others = observe.split_mine(observe.parse_tasklist(self.LIST), own_session="3", own_user="bring")
        self.assertEqual((mine, others), (["7788"], ["4120", "9001"]))


if __name__ == "__main__":
    unittest.main(verbosity=1)
