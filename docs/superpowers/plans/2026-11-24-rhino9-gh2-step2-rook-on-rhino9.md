# Rook installs and runs on Rhino 9 (step 2) — plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans (inline, one session). Steps use
> checkbox (`- [ ]`) syntax. Phase C is written here as requirements and tests only; its mechanism is fixed
> after Phase A has measured Rhino 9 and the owner has chosen (Task 6).

**Status:** draft 3, 2026-11-24. **The owner answered D1, D2 and D3 on 2026-11-24 (section 4) and Phase A
is running.** Phase C still waits for Task 6. Draft 2 was written after Astra's round 12 (`artifacts\rhino9-gh2\review\astra-round12-review.md`,
"fit after the listed changes"; 14 findings, each checked, all folded in — section 6). Not approved. No
repository file has been changed. Draft 1 is described in section 6.

**Goal:** Rook loads on the first start of Rhino 9 with no manual step, on a profile that already has
Rhino 8 with Rook 1.8.0 — and that existing installation is not changed by it in any way.

**Approach:** measure first, then build. Phase A measures, from restored baselines, how Rhino 9 comes to know
a plug-in and which file it loads (N1–N3 of the proposal). Phase B puts the result and a mechanism to the
owner. Phase C builds the smallest thing that adds Rhino 9: under the recommended decision D1 that is a
separate small setup that carries the released 1.8.0 plug-in files and writes only Rhino 9's own places.
Phase D proves it, and proves Rhino 8's Rook is as it was.

**Spec:** `docs\superpowers\specs\2026-11-21-rhino9-gh2-campaign-proposal.md` — section 2.1 (E1–E4, N1–N4),
row R1, boundary B2, slice S1, risk K6; kept by the foundation design, section 7, step 2. Claims:
`artifacts\rhino9-gh2\claims-ledger.md` section A. The owner's words for this step (2026-11-24): "Rook
installs and runs cleanly on Rhino 9 (side-by-side with Rhino 8 / Rook 1.8.0 completely untouched, and rook2
untouched)."

**Evidence classes:** LIVE = read on this machine on 2026-11-24 (`artifacts\rhino9-gh2\step2\inventory\`, and
the checks named in `step2\progress.md`); STATIC = read in the repository at `main` `caa6c8aa`; DOC = McNeel's
public pages, read by a fetching sub-agent and, separately, by Astra — **not opened by me**; LEDGER = an
existing ledger row.

## Global constraints

- The existing Rook 1.8.0 is not changed: not its plug-in files and records for Rhino 8, not the shared
  runtime under `%LOCALAPPDATA%\Rook\`, not the user's client registrations, not its uninstaller. No Rook
  process is stopped. (Requirement I-2 says how this is shown.)
- The `rook2` repository is never touched. Its installed files are never deleted, moved or edited.
- Installers and uninstallers are run only by the owner. So are sign-ins, Windows accounts, virtual
  machines and any Windows feature or system setting.
- `feat/gh2-reader` stays local. Step 2's code goes on its own branch from `main` in its own worktree;
  commits only on the owner's word; no push, pull request or merge without it.
- Nothing is deployed into an installed plug-in folder by a build.
- Rook's MCP tools for live work in this session; no raw HTTP, no keyboard automation.
- Every check is shown able to fail. Every result is a file naming the Rhino build, the process and the
  script hash. A proof includes an observation the code under test did not produce.
- Not in step 2: the GH2 bridge, `gh2_*` tools, the readers, `PersistentData`, the file trace (parked for
  step 1b / before 4a); macOS; Rhino.Inside.Revit on Rhino 9 (boundary B2).

## 1. What this machine has (checked 2026-11-24)

| # | Fact | Class | What it means |
|---|---|---|---|
| M1 | Rhino 9.1.26315.13001 in `C:\Program Files\Rhino 9\`; Rhino 8.38.26314.02001 beside it; each with its own `HKLM\SOFTWARE\McNeel\Rhinoceros\<v>\Install` key | LIVE | Both hosts are here |
| M2 | `HKLM\…\Rhinoceros\7.0\Install` exists and holds **Rhino 9's** paths | LIVE | Detection must read the exact version's key and check the file it names |
| M3 | **No Rhino 9 C++ SDK is installed**: only `C:\Program Files\Rhino 8 SDK\` (8.29.26063.11001), no `SDK\9.0` key. `RookNative.vcxproj` imports the 8.0 SDK's property sheet; toolset `v143`. The one Visual Studio found (2022, 17.14) has `v143` only | LIVE + STATIC | The project is configured for the Rhino 8 SDK, and this machine cannot build against Rhino 9's today |
| M4 | McNeel: Rhino 9 for Windows loads plug-ins built with the Rhino 6, 7 or 8 C++ SDK ("should load and run without modification"); Rhino 8 does not load a plug-in built with the Rhino 9 SDK; the Rhino 9 SDK wants Visual Studio 2026 or a Visual Studio that provides the `v145` toolset | DOC | One native binary built with the Rhino 8 SDK can serve both hosts; a Rhino 9 SDK build would be a second binary that Rhino 8 cannot load |
| M5 | .NET SDKs 9.0.318, 10.0.204; runtimes 6 to 10.0.15. Rhino 9 ships start-up settings for .NET 8, 9, 10; Rhino 8 for 7, 8, 10. McNeel: Rhino 9 uses .NET 10 by default and asks authors to target `net10.0`; .NET Framework is deprecated there | LIVE + DOC | — |
| M6 | Ledger A1: Rhino 9 here ran on .NET 10.0.15 and loaded Rook's `net8.0` companion. `RookNative.rhp` and `net8.0\Rook.rhp` in Rhino 8's folder and in the package staged for Rhino 9 are byte-identical and both carry the hashes of the 1.8.0 release manifest | LEDGER + LIVE | The released 1.8.0 files are the ones seen working in Rhino 9. `Compat.exe` (shipped with Rhino 9) can check the managed one; the native one needs the live proof |
| M7 | The companion targets `net8.0;net7.0;net48`; its Core targets take RhinoCommon from Rhino 8's folder by default (overridable), `net48` from an 8.x package | STATIC | Managed code is compiled against Rhino 8's interface |
| M8 | Rhino 8's records (HKCU `8.0\Plug-Ins`): RookNative → `8.0\Plug-ins\RookNative\RookNative.rhp`; Rook → `…\net8.0\Rook.rhp`, `LoadProtection = 1`. The 1.8.0 setup log of 2026-11-21 shows the installer writing them. Not every value there today is the installer's (the command list has one more command than the installer writes) | LIVE + STATIC | Records written before Rhino starts are how Rook is known to Rhino 8 |
| M9 | Rhino 9's records (HKCU `9.0\Plug-Ins`): RookNative → `packages\9.0\Rook\1.8.0\RookNative.rhp`; Rook → `…\net8.0\Rook.rhp`, no `LoadProtection` value. **Who wrote each value is not established** (package discovery, migration, or the one load by path of A9). A third record, Rook2Companion, points at a file that was moved away | LIVE | Says where Rhino 9 looks now, not how it got there |
| M10 | On disk: `8.0\Plug-ins\RookNative\` 194 files; `packages\9.0\Rook\1.8.0\` 151 files; two campaign leftovers under `9.0\`. Rhino 9's settings file names both Rook ids, once under `TestAutoMigratePlugInCache` | LIVE | This profile is not clean and cannot answer N1 |
| M11 | The 1.8.0 installer ran here on 2026-11-21 20:52 and wrote a new uninstall entry (its log). **Today that entry reads "Rook version 1.7.0", install date 2026-10-19.** The uninstaller files in `%LOCALAPPDATA%\Rook\app\` are from 2026-11-21. What rewrote the entry is not known | LIVE | Windows would uninstall with the 1.8.0 uninstaller while showing 1.7.0. For the owner to know; step 2 does not touch it |
| M12 | `installer\RookSetup.iss`: per-user; one `AppId`; every destination and registry line is `8.0`; the plug-in component cannot be unticked; its install-time deletions and its uninstall list are unconditional and name Rhino 8's folder, the shared runtime and the user's client registrations; "Rhino present" = HKCU `…\8.0` exists | STATIC | Any second host added to *this* installer shares its identity, its deletions and its uninstall — see D1 |
| M13 | `installer\post_install.py` and `rook doctor --plugins` (`mcp_server\src\rook\doctor.py:708`) check Rhino 8's folder only, all three companion builds; `scripts\validate-release-artifacts.ps1` requires paths ending `RookNative\RookNative.rhp` and a runtime name equal to the companion's folder; `install.ps1` (the documented source-clone installer) and the helper scripts are `8.0` only | STATIC | A valid Rhino 9 install would fail these checks, and a broken one could pass on Rhino 8's files |
| M14 | Product code that assumes Rhino 8: `workbench.py:46` (the exe `rhino_launch` falls back to), `GameExportHandler.cpp:99` (`rhinoVersion: "8"`), `local_testing_proof.py:742`, `scripts\run_rhino_runtime_harness.py:8` | STATIC | Small faults on Rhino 9; none stops loading |
| M15 | The record a running Rhino publishes for Rook has no Rhino version, and `rhino_sessions` shows none. With several hosts and no binding, a changing call is refused and a reading call picks one and says so (`targeting.py:1209–1233`; tests `test_multi_instance_targeting.py:153, 169`) | STATIC | A model can bind by process id but cannot see which host is Rhino 9 |
| M16 | RookNative loads the companion by plug-in id after start-up: it sets the companion's load protection itself, then loads; real failures (3) are counted apart from "Rhino busy" waits within 120 s; readiness of the Grasshopper callbacks is checked separately. The source comment that the companion must be known before Rhino starts is the author's assumption, not a measured Rhino 9 rule | STATIC | This is the code behind A9 / N3; the cause of A9 stays open |
| M17 | Hyper-V is running. A local account `rook-testing-user` exists; what it is for and what has run in it, I do not know. The repository and its Python environment are readable by other local accounts. Inno Setup 6 is installed. `installer\output\Rook-Setup-1.8.0.exe` matches the release manifest | LIVE | Candidate rigs; a proof client can run from the repository in another account; the real 1.8.0 installer is at hand |
| M18 | No root `tests\` folder exists on `main`; live suites are `mcp_server\tests\*_live.py` (69 files) | LIVE | Draft 1 named a file that is not there |
| M19 | No Rhino was running during the checks; nothing was started, installed or changed | LIVE (at that moment) | — |

## 2. Requirements (fixed now)

Each has the observation that passes it and one thing that must make it fail.

- **I-1 Detection.** Rhino 9 is present only if the 64-bit `HKLM\…\Rhinoceros\9.0\Install` names an existing
  exe whose product version begins `9.`. *Fails on:* a `7.0` key pointing at Rhino 9 (M2); a `9.0` key
  pointing at Rhino 8's exe; a `9.0` key naming a missing file.
- **I-2 The existing Rook is untouched.** Adding, repairing or removing Rhino 9 support writes, deletes and
  stops nothing outside a closed list: the Rhino 9 plug-in location chosen in Phase B, Rhino 9's records for
  Rook's two ids, and the new setup's own folder and uninstall entry. *Shown by, together:* (a) every action
  in the setup script lies inside the list (a test that reads the script as the compiler expands it);
  (b) the setup's own log of a real run names no path or key outside it; (c) snapshots before and after —
  hashes **and** write times of Rhino 8's plug-in folder, the shared runtime, the 1.8.0 uninstaller and its
  log, Rhino 8's records, and hash and time only (never content) of the files that hold the user's client
  registrations; (d) the list of running Rook processes is the same; (e) Rhino 8 then passes I-4 through the
  client that was configured before, and its chat service answers. *Fails on:* a planted write to Rhino 8's
  folder; a file deleted and rewritten identically (write time); a stopped Rook process.
- **I-3 First start.** After the setup, a plain start of Rhino 9 has both plug-ins loaded and the
  Grasshopper callbacks ready within a stated time, with no dialog, before any Rook command is issued —
  also where Rhino 9 has never been started. *Fails on:* the companion's record removed before the start.
- **I-4 Proof of a host.** For the process just started, whose id was taken when it was launched: the two
  modules' paths read from outside Rook; a ping bound to that id; one typed create and the Grasshopper 1
  slider-to-panel check, each read back by a script that also reports the process id it runs in. With two
  hosts open, both are inspected after both creates. *Fails on:* binding to the other host; the object
  deleted before the read.
- **I-5 Two hosts.** Sessions bound to Rhino 8 and to Rhino 9 each reach only their own process, for a
  Rhino call and for a Grasshopper call; unbound, a changing call is refused and a reading call names the
  host it picked (today's behaviour, M15 — checked, not changed). That the session list does not say which
  host is Rhino 9 is a stated limit of step 2 (L-2).
- **I-6 Removal.** After removing Rhino 9 support: its files and the records the setup wrote are gone, and
  a fresh Rhino 9, watched from outside Rook for a stated time, loads no Rook module from the removed
  location. Whether Rhino 9 then picks up Rhino 8's copy by itself is Phase A's question (U-2); the
  expected result is written before the run. Rhino 8 passes I-4.
- **I-7 rook2.** If Rhino 9 has anything under RookNative's plug-in id that is not this setup's own — a
  record naming another file, such files with no record, a record naming a missing file — the setup stops
  before its first write and says what it found. *Shown by:* fixtures for each form, and equal snapshots
  that include hashes of the foreign files.
- **I-8 Refusals.** No Rhino 9 (I-1), no Rook 1.8.0, Rhino 9 running: each ends before the first write
  with its cause and a non-zero exit in a silent run. Rhino 8 running is **not** a reason to stop, and
  nothing of it is stopped.
- **I-9 Stated limits**, written in the setup's first page and its readme: L-1 Rhino 9 started on
  .NET Framework is not supported; L-2 hosts are told apart by process id only; L-3 `rhino_launch` starts
  Rhino 8; L-4 `rook doctor --plugins` reports Rhino 8 only; L-5 an export manifest says Rhino 8;
  L-6 Rhino.Inside.Revit on Rhino 9 and macOS are not covered.

## 3. Not decided until measured

- **U-1 Mechanism.** How Rook becomes known to Rhino 9: files in the ordinary plug-in folder, a package
  folder, with or without records written beforehand. Draft 1 guessed "ordinary folder with records"; that
  is a guess.
- **U-2 Inheritance.** What Rhino 9 does by itself with Rook's Rhino 8 records, on its first ever start and
  later (ledger A7).
- **U-3 What works in Rhino 9** beyond ping, one create and one Grasshopper 1 edit (N4).

## 4. Decisions — answered by the owner on 2026-11-24

- **D1: O1.** "Only add Rhino 9 for now … only add Rhino 9 beside 1.8.0; leave 1.8.0 untouched."
- **D2:** `rook-testing-user` is "an old disposable test account I created in April — yes, we can use it."
  The owner runs Task 4 there when away from the desk, not while working. "Please run 1 replicate per
  diagnostic case in Task 4 and 2 replicates on the winning mechanism."
  The Hyper-V part first came back as unfilled template text. Asked again the same day ("Do you already
  have a Windows VM in Hyper-V, or should the two clean-machine rows be deferred?"), the owner answered
  **"Defer VM rows"**. Rows R-14 and R-15 are not run in step 2. My reading, not the owner's words: they
  go to the plan for the next Rook release (M12–M15), where a clean machine is needed anyway. What step 2
  loses by this is stated in §5.
- **D3: O1.** The released 1.8.0 binaries.

What was put to the owner:

- **D1 — may this step change the existing Rook 1.8.0 at all?** This is the decision most of the plan
  follows from.
  O1: **No.** Step 2 delivers a separate small setup, "Rook for Rhino 9", with its own identity. It carries
  the released 1.8.0 plug-in files, requires Rook 1.8.0 to be installed, writes only Rhino 9's places
  (I-2), and is removed on its own. No product code changes; limits L-1 to L-5 are stated. The work of
  teaching the main installer, `post_install.py`, `rook doctor`, the release validator and the session list
  about two hosts (M12–M15) becomes a separate plan for the next Rook release, where upgrading Rhino 8's
  Rook is what a release does.
  O2: **Yes, as a release does.** Step 2 changes the main installer and the product now; whoever installs
  it gets a new Rook on Rhino 8 as well. Larger, and "Rook 1.8.0 untouched" then holds only until that
  install.
  **Recommended: O1.** It is what the owner's sentence says, it needs no new build of either plug-in (M6),
  and I-2 can be shown strictly. Phase A is the same under both.
- **D2 — where the measured runs happen.** Needed from the owner in any case: what `rook-testing-user`
  is, whether it may be used, and a Rhino 9 sign-in there.
  O1: that account, with Rhino 9's per-user state put back to a recorded baseline by script before every
  run (Task 4), for all of Phase A and most of Phase D; plus one Hyper-V machine (Windows, Rhino 8, the real
  Rook 1.8.0 installer, then Rhino 9) for the three rows only a machine that never had Rook can show.
  O2: the virtual machine for everything (cleanest; a checkpoint restored by hand before each of roughly
  forty runs).
  **Recommended: O1.**
- **D3 — binaries for Rhino 9.** O1: the released 1.8.0 `RookNative.rhp` and `net8.0` companion, checked
  against the release manifest. O2: new builds against Rhino 9 (its SDK, the `v145` toolset, a `net10.0`
  companion). **Recommended: O1**; under D1-O1 it is the only choice that leaves 1.8.0 one product.
- Not a decision: a profile with rook2 is refused (I-7); the takeover option of draft 1 is dropped, since
  rook2 is not to be touched.
- Later, at Task 10 and only if the owner wants this profile used: what happens to this machine's
  leftovers (M9, M10). Hand steps are in `artifacts\rhino9-gh2\deploy\README.md`.

## Review focus

- RF-1 A Rook 1.8.0 user installs Rhino 9 and starts it before running anything of ours (U-2). Task 4 cases G-1, G-2; Task 9 row R-10 (R-14 would also show it, but is deferred).
- RF-2 The setup runs where Rhino 9 has never been started. Task 4 baseline B0; Task 9 row R-9.
- RF-3 A record for Rook's ids already points elsewhere: a different existing copy, a missing file. Task 4 cases G-3, G-4; Task 9 row R-8.
- RF-4 The setup run while Rhino 8 is working with Rook. Task 9 row R-6.
- RF-5 A check that passes because Rhino 8's files satisfy it (M13). Task 2 step 3; Task 9 step 1.

---

## Phase A — measure (no repository change; everything under `artifacts\rhino9-gh2\step2\`)

### Task 0: outside read of the plan — done

- [x] Astra round 12 read draft 1 (log header `sandbox: read-only`). Findings checked against the files and
  folded in (section 6).

### Task 1: a snapshot of a profile, and a comparison of two

**Files:** create `step2\tools\snapshot.ps1`, `step2\tools\compare_snapshots.py`, `step2\tools\test_snapshot.ps1`.

**Produces:** `snapshot.ps1 -Out <file.json> -Scope narrow|wide` — read-only.
*narrow* (I-2, I-6, I-7): every value of every plug-in record under HKCU and HKLM `…\Rhinoceros\{8.0,9.0}`
(top level and each `Scheme: *`) whose key is one of Rook's ids (`a38e0e8f…`, `b7e4a8c9…`, `f395775e…`) or
whose values name Rook; the lines of each Rhino settings file naming those ids; path, size, SHA-256 and write
time of every file under Rhino 8's Rook folder, the Rhino 9 plug-in and package locations, any `Rook2`
folder, `%LOCALAPPDATA%\Rook\app\` and `…\venv\` (hash for files under 5 MB, size and time above); the whole
uninstall entry; hash and time, never content, of the files holding client registrations; the Rook
processes running.
*wide* (Task 4): a listing with sizes and times of everything under `HKCU\Software\McNeel`,
`%APPDATA%\McNeel`, `%LOCALAPPDATA%\McNeel`, `C:\ProgramData\McNeel`, and the `HKLM` plug-in keys of 8.0 and 9.0.
`compare_snapshots.py a.json b.json [--allow <list file>]` prints every difference and exits 1 if one lies
outside the allowed list.

- [ ] **Step 1:** write `test_snapshot.ps1` on a throwaway tree and registry key. Expected results: no
  difference when nothing changed; exactly one named difference for — one byte changed, a file added, a
  file deleted and rewritten identically, one registry value changed, a scheme record added, a process gone.
  Run it. Expected: FAIL (tools missing).
- [ ] **Step 2:** write the tools; run the test. Expected: all pass.
- [ ] **Step 3:** in a copy, make the comparison ignore write times; run the test. Expected: the
  "rewritten identically" case fails.
- [ ] **Step 4:** baseline of this profile, narrow: `step2\evidence\baseline-main-profile.json`. Expected:
  Rhino 8's 194 files equal the manifest of ledger A5.

### Task 2: proving a host (I-4), and a client for another account

**Files:** create `step2\tools\observe_process.ps1` (from outside: modules and their paths by process id,
Rhino and .NET versions, the companion-load log of that process — built on `deploy\verify-rhino9-load.ps1`),
`step2\tools\inside_check.py` (run inside Rhino; reports its own process id with everything it finds),
`step2\tools\prove_host.py` (runs from the repository's Python environment in any account, M17; bound to one
process id; uses Rook's own client code, not hand-made requests), `step2\tools\host_proof.md`.

**Produces:** `host-proof-<rhino>-pid<pid>.json` with: launched process id, Rhino build, .NET version, both
module paths, companion-load log, time to callbacks ready, ping, created object found inside (with the
inside process id), slider, panel, wire and value found inside.

- [ ] **Step 1:** check before asking for any owner time: `prove_host.py` run as this user against Rhino 9
  as staged; the same from a folder and environment as another account would have them (no Rook runtime, its
  own `%TEMP%\rook`); that it leaves the narrow snapshot unchanged. Expected: all fields filled; snapshot equal.
- [ ] **Step 2:** against Rhino 8. Expected: paths under `8.0\Plug-ins\RookNative\`.
- [ ] **Step 3:** make it fail three ways: bound to the other host's id with both open (the inside id
  differs from the launched id); object deleted before the read; a proof file for Rhino 9 built while only
  Rhino 8 runs (RF-5). Each must report failure.

### Task 3: what works in Rhino 9 today (U-3, N4)

- [ ] **Step 1:** `Compat.exe` on the released `net8.0\Rook.rhp` against Rhino 9. Keep the output.
- [ ] **Step 2:** read how `mcp_server\tests\*_live.py` choose a host. If they can be bound to one process,
  run them against Rhino 9 and against Rhino 8 as the control; if not, say so and do not run them.
- [ ] **Step 3:** one call each through the tools, read back independently: chat panel opens and its service
  answers health (and which Python it started, from which folder); RookVision panel; viewport capture; one
  block tool; `chirp_create`; `rhino_export`.
- [ ] **Step 4:** `step2\report\feature-sweep.md`: works / fails / not applicable, with evidence, and for
  each failure whether Rhino 8 fails the same way. Failures become stated limits or go to the owner.

### Task 4: how Rhino 9 comes to know a plug-in (U-1, U-2; N1–N3) — needs the owner

**Files:** create `step2\tools\baseline.ps1` (`-Record <name>` keeps Rhino 9's per-user state — the set
Step 2 finds; `-Restore <name>` puts it back; refuses outside the test account), `step2\tools\prepare_case.ps1`
(one state; journals what it writes), `step2\tools\run_cases.ps1`, tests for each on a throwaway tree.
Payload: the released 1.8.0 files, checked against the release manifest.

**Baselines:** B0 = Rhino 9 never started in the account. B1 = Rhino 9 started and closed once, no Rook.
Every run starts from a restored baseline; nothing is "undone".

**One run:** restore → prepare → snapshot → start Rhino 9 (id taken at launch) → observe from outside until
both plug-ins are loaded and the Grasshopper callbacks are registered, or 150 s; no command is issued → close →
start again with nothing changed → observe → close → snapshot. No load by path, no repair.

**Replicates (the owner, 2026-11-24):** every case once. Then a second run of each *candidate* — a case
among F-2, F-3, F-4 (either baseline) whose **first** start had both plug-ins loaded from the prepared
location and the callbacks registered. The rule is in `cases.json` before the run; the runner applies it.
A statement resting on one run says so.

**What a run measures** (changed from draft 2, ruling in the ledger): the account has no Rook runtime, so
no ping, create or Grasshopper edit is made in Task 4. Loaded modules and their paths are read from the
process; the companion-load log, the companion's status file and RookNative's discovery record (which lists
the Grasshopper routes only once the callbacks are registered) are read from disk; top-level windows of the
process are listed to see a dialog. The full proof of I-4 is Phase D's, where the account has Rook 1.8.0.

**Attended and unattended:** runs from baseline B0 come first and are attended — a first ever start may show
Rhino's own dialogs, and nothing here presses a key. The rest is unattended; a start that is not ready or
not closed in time is recorded and that process ended.

| Case | Files | Records for Rhino 9 | Baseline | Question |
|---|---|---|---|---|
| F-1 | ordinary folder `9.0\Plug-ins\RookNative\` | none | B1 | Do files alone do anything? |
| F-2 | ordinary folder | both, as the 1.8.0 installer writes them for 8.0, with these paths | B1, B0 | Records beforehand: first start, second start |
| F-3 | package folder `packages\9.0\Rook\1.8.0\` + `manifest.txt` (layout as staged here: native at the root, `net8.0\` child) | none | B1, B0 | Package alone: first start (A9 again?), second start |
| F-4 | package folder | both | B1 | Does a record change the package's first start? |
| F-5 | ordinary folder | native only; then companion only | B1 | Which record does the failing step need? |
| G-1 | Rook 1.8.0 in Rhino 8's folder with Rhino 8's records, nothing for 9 | none | B0 | What does Rhino 9 inherit on its first ever start (A7)? |
| G-2 | as G-1 | none | B1 | And later? |
| G-3 | package folder **and** a second copy in the ordinary folder | records pointing at the ordinary copy | B1 | Two valid copies: which loads? |
| G-4 | ordinary folder | records pointing at a missing file | B1 | A stale record |
| G-5 | F-2 or F-3, whichever worked, with the companion's `LoadProtection` absent, then `0` | — | B1 | Does the value matter when RookNative sets it itself (M16)? |
| H-1 | (not in the unattended run) the first case where the companion failed, repeated with Rhino's own lookup of its id, path and protection read at start-up | — | as that case | What Rhino exposes when it fails; a load by path only on a further, separate run |

- [ ] **Step 1:** write and test the three tools on a throwaway tree, including `-Restore` after an
  interrupted run. Show each test fails when its rule is broken.
- [ ] **Step 2 (owner, in the test account):** start Rhino 9 never → `baseline.ps1 -Record B0` with a wide
  snapshot; start and close Rhino 9 once → wide snapshot → `-Record B1`. The difference of the two wide
  snapshots is the set `baseline.ps1` restores. Restore B0, take a wide snapshot. Expected: equal to B0's.
  Machine-wide state the account inherits (`HKLM`, `ProgramData`) is listed, not restored.
- [ ] **Step 3 (owner):** two commands from `step2\RUN-SHEET.md` — the attended part, then the unattended
  part. **Together they start and close Rhino 9 about thirty-five times and write and remove Rook's files
  and records in that account only.**
- [ ] **Step 4:** read every evidence folder; write `step2\report\registration.md`: per case and run — what
  loaded from where, the companion-load log, time to ready, what Rhino wrote. State only what both runs of a
  case show, and call it behaviour of this Rhino 9 build in an account on a machine that has had Rook.

## Phase B — decide

### Task 5: the mechanism note

- [ ] **Step 1:** `step2\report\mechanism.md`: the mechanism for U-1 with the cases that support it and
  the case that would have refuted it; what the setup does in the states of G-1 to G-4; the expected result
  of I-6 given U-2; the limits; which failures of Task 3 need the owner.
- [ ] **Step 2:** Astra reads the reports and the note (round 13). Check its findings; fold in.

### Task 6: the owner's choice

- [ ] **Step 1:** put the note to the owner. **Nothing in Phase C starts before the answer.** Phase C is
  then written out in full (files, exact values) in this plan.

## Phase C — build (under D1-O1; branch `feat/rhino9-addon` from `main`, worktree `C:\UDEV\Rook\.claude\worktrees\rhino9-addon`)

Under D1-O2 this phase is replaced by a plan for the main installer and the product (M12–M15).

### Task 7: the setup script — `installer\rhino9\RookRhino9Setup.iss` (new; `RookSetup.iss` is not edited)

- [ ] **Test first (I-2a):** a guard test, in the style of `scripts\tests\release-installer-guards.tests.ps1`,
  reads the script as the compiler expands it and fails if any file, registry, delete, run or uninstall
  action names a place outside I-2's list, or if the `AppId` equals the main installer's.
- [ ] **Test first (I-1, I-7, I-8):** the detection and refusal code run against registry and folder
  fixtures: the three I-1 fixtures; no Rook 1.8.0; the three I-7 forms; Rhino 9 running; Rhino 8 running
  (must proceed).
- [ ] **Test first (payload):** every plug-in file the script carries has the hash the 1.8.0 release
  manifest gives it; a changed byte fails the build.
- [ ] Write the script: per-user, own `AppId`, own folder for its uninstaller and log; the payload; the
  registration Phase B chose; the chat manifest for Rhino 9 as Phase B found it must be; first page and
  readme with L-1 to L-6; always writes a setup log.

### Task 8: build a candidate

- [ ] Compile with Inno Setup. Run the guard tests and the repository's unit suite. Keep the hashes. The
  setup is **not** run by me.

## Phase D — accept (the owner runs the setup)

### Task 9: the rows

Each row: restore the initial state → narrow snapshot → the operation, with its log → snapshot → start the
host(s) → I-4 for every host meant to have Rook, observation from outside for a host meant not to → close →
snapshot → `compare_snapshots.py --allow` for I-2. Expected writes and exit result are written in
`step2\evidence\<row>\expected.json` **before** the run.

| Row | Initial state | Operation | Must show |
|---|---|---|---|
| R-1 | Rhino 8 + Rook 1.8.0 verified (I-4), Rhino 9 at B1 | add | I-3, I-4 on 9; I-2 |
| R-2 | after R-1 | add again | nothing differs from R-1's end |
| R-3 | after R-1, one Rhino 9 plug-in file deleted; then one record changed | repair | restored; I-4 on 9; I-2 |
| R-4 | after R-1 | remove | I-6; I-2 |
| R-5 | after R-4 | add | as R-1 |
| R-6 | R-1's state, Rhino 8 running with Rook, a client connected | add, then remove | Rhino 8's session keeps working throughout; I-2(d) |
| R-7 | R-1's state | silent add; silent remove | exit 0; no dialog; I-2 |
| R-8 | Rhino 9 with a stale record; with a second copy under another path (G-3, G-4) | add | what Phase B fixed for these |
| R-9 | Rhino 9 at B0 | add | I-3 on Rhino 9's first ever start |
| R-10 | Rhino 9 has inherited Rook from Rhino 8 (G-1's end state, if that happens) | add; remove | Rhino 9 loads its own copy; after removal, what Phase B fixed |
| R-11 | each refusal of I-8 and each form of I-7, silent and not | add | stops before the first write; snapshots equal; cause named; exit code |
| R-12 | after R-1, both hosts open | — | I-5 |
| R-13 | account A has it; account B does not | B adds and removes | A unchanged |
| R-14 | **DEFERRED by the owner 2026-11-24, not run in step 2.** virtual machine: Windows, Rhino 8, Rook 1.8.0 by its real installer, **then** Rhino 9 — one checkpoint before Rhino 9's first start, one after | add at each | I-3, I-4, I-2 on a machine that never had this campaign's files |
| R-15 | **DEFERRED by the owner 2026-11-24, not run in step 2.** virtual machine: Rhino 9 and Rook 1.8.0, no Rhino 8 | add | recorded outcome; supported or a stated limit |

- [ ] **Step 1:** on R-1, show the checks can fail on a real run: remove the companion's record before the
  start (I-3 must fail); present Rhino 8's proof as Rhino 9's (I-4 must fail); touch one file in Rhino 8's
  folder during the run (I-2 must fail).
- [ ] **Step 2:** run the rows. A failed row is classified — the setup, the product, Rhino, or the check —
  before anything is changed.

### Task 10: this profile — only if the owner chooses it

- [ ] After R-1 to R-13 pass (R-14 and R-15 are deferred). The owner decides about the leftovers (M9, M10), runs the setup. I-4 on both
  hosts; I-2 against Task 1's baseline.

### Task 11: report

- [ ] `step2\report\step2-report.md`; ledger section H (each claim with what it does not cover); N1–N3
  restated; Astra reads the results (round 14); memory and hand-over note.
- [ ] Put to the owner: commit; whether the setup is given to anyone; the plan for the next release (M12–M15).

## 5. What step 2 will not establish

Rook's features one by one on Rhino 9 beyond Task 3's single calls; behaviour after a later Rhino 9 update;
a profile on a network or synced drive; Rhino.Inside.Revit with Rhino 9; a build against the Rhino 9 SDK;
why A9 happened, unless a case reproduces it.

With rows R-14 and R-15 deferred (owner, 2026-11-24), also not established in step 2: the setup on a
machine that never had this campaign's files or a development build of Rook — every run in step 2 is on
this one machine, in the test account or this profile, with this machine's Rhino installs and machine-wide
state; Rook 1.8.0 put there by its real installer rather than by copying the 93 files it wrote; and Rhino 9
with Rook where Rhino 8 is not installed. Until those two rows are run, the setup is shown for this machine
only and should not be described as tested on a clean machine.

## 6. What changed from draft 1 (Astra round 12, each finding checked)

- R12-01 (root): draft 1 let one installer upgrade the existing Rook 1.8.0 (its case C-5, its common file
  list, a new native binary, an install on the owner's profile). Now decision D1, with "no" recommended and
  the plan built on it.
- R12-02: draft 1's test for "Rhino 8 unchanged" compared file lists and final hashes. The main installer's
  deletions, its uninstall, its process sweep and the user's client registrations were outside it. I-2 is
  now a closed list of writes, shown five ways.
- R12-03, -04, -05: draft 1's cases changed several things at once and "undid" between runs. Now one thing
  per case, every run from a restored baseline, first and second start both recorded, no repair in a
  measured run. M16 corrected: RookNative sets load protection itself.
- R12-06, -07, -13: acceptance rows now have an initial state, an operation and what must be shown;
  added: add-only, repair of a damaged install, remove-only, silent runs, a host running, two accounts,
  Rhino 9 installed after Rook; rook2 in three forms; each requirement has a way to fail.
- R12-08: draft 1 said an unbound session silently takes the first host. Wrong for the tools: changing
  calls are refused, reading calls say what they picked (verified in `targeting.py` and its tests). M15 and
  I-5 corrected.
- R12-09, -10: `post_install.py`, `rook doctor` and the release validator would reject a valid Rhino 9
  install or pass a broken one (M13). Under D1-O1 they are not touched and L-4 says so; under O2 they are
  the first work.
- R12-11: M8, M9, M11 reworded to what is established. The uninstall entry was re-read in full: written by
  the 1.8.0 setup on 2026-11-21 (its log), reading 1.7.0 today.
- R12-12: the Rhino 9 SDK wants the `v145` toolset, not necessarily a new Visual Studio; both copies of the
  two plug-in files match the release manifest (re-checked by me).
- R12-14: Task 3 named a test file that does not exist; the expected `rhino_launch` failure was unreliable
  and is dropped; the proof client for another account is checked in Task 2 before any owner time.
