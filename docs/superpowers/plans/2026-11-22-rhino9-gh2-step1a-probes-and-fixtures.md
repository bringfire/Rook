# Rhino 9 + Grasshopper 2 — Step 1a (Format Probes and Fixtures) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Measure, in Rhino 9 on this machine, how Grasshopper 2 stores and resolves what a definition brings in, and produce the fixture files, the first examined-types table and the report that step 3 (the readers) and step 4a (admission) are planned from.

**Architecture:** A small probe harness runs cases inside Rhino 9 through Rook's `rhino_execute`. Every case names the wrong explanation it rules out, has a control matched to it, and is judged by an observer the code under test did not produce. Each observer answers one question only (table below). Risky cases run in a Rhino 9 started for them, under a watchdog that ends that process at a deadline. Nothing a user runs is built; nothing leaves `artifacts\rhino9-gh2\`.

**Tech Stack:** CPython 3.13 + pythonnet inside Rhino 9.1 (via `mcp__rook__rhino_execute`); PowerShell 7 for out-of-process helpers; Windows' built-in event tracing (`logman`, `tracerpt`) for the file trace; Python standard library run as `C:\UDEV\Rook\mcp_server\.venv\Scripts\python.exe -I` for byte-level tools; one .NET 8 console program for the oracle.

**Spec:** `C:\UDEV\Rook\docs\superpowers\specs\2026-11-22-rhino9-gh2-foundation-design.md` (revision 3, approved on its stated scope 2026-11-22). Sections this plan implements: 5.3 (F-1 to F-6), 7.1 (P-0 to P-14), the stop conditions of 5.6, PL-3 of 5.10, and the appendix. Evidence so far: `artifacts\rhino9-gh2\claims-ledger.md`. Reviews this plan answers: `artifacts\rhino9-gh2\review\astra-round6-review.md` section 4 (R6-05 to R6-08) and `astra-round7-review.md` (R7-01 to R7-10, on the first draft of this plan; its claims were checked in `astra-round7-check.out.txt`).

## Global Constraints

- **GC-1.** Everything runs in Rhino 9 on a developer machine, on files this campaign writes or that McNeel ships. Shipped examples (`C:\Program Files\Rhino 9\Plug-ins\Grasshopper2\Documentation\English\Example Files`) are read in place, never copied.
- **GC-2.** All output goes under `C:\UDEV\Rook\artifacts\rhino9-gh2\step1a\` (git-ignored). **No commits, no branches, no pull requests** in this step. Nothing is published, posted or sent anywhere (PL-6).
- **GC-3. Containment.** Every file a case creates, moves, links or lets GH2 write lives under `step1a\scratch\<case>-<nonce>\`, which holds two disposable sibling folders: `root-in\` (stands for a trusted folder) and `root-out\` (stands for "outside"). A case that sends something "outside" sends it to `root-out\`, never to a real folder. A case that changes the process's current directory sets it to a folder there and restores it.
- **GC-4.** Rhino 8 with Rook 1.8.0 is not touched. The `rook2` repository is not touched. No installer is run. After **every** start or restart of Rhino, before anything is changed, the bound process is confirmed from inside it to be Rhino 9 (`Rhino.RhinoApp.Version` major 9 and the executable path under `C:\Program Files\Rhino 9\`); a mismatch stops the task.
- **GC-5.** Use Rook's MCP tools to reach Rhino (`rhino_sessions`, `rhino_set_active_instance`, `rhino_ping`, `rhino_execute`); never raw HTTP. No keyboard automation, and nothing is sent to any window.
- **GC-6.** Evidence rule B4: each case saves its output with the Rhino build, the Grasshopper2 assembly version and MVID, the process id and start time, and the SHA-256 of every script that ran; a proof includes an observation the code under test did not produce; every check is shown able to fail.
- **GC-7.** Rules for every probe (design 7.1): an independent observer and a control; one change at a time; "could not be measured" and "cannot be measured until 1b" are outcomes. A held case and its unheld control use the same barrier and the same order of events; they differ only in the hold.
- **GC-8.** Every result is limited to the plug-in set P-0 observed, this GH2 build, the `DocumentIO` flags used, and the fixtures used. An answer never says more than its observation.
- **GC-9.** Fixtures are written only through GH2's public interface inside Rhino 9 (F-1). A file made any other way (zip surgery, bytes) is stored under `fixtures\negative\`, marked as such, and is never a positive witness.
- **GC-10.** The byte-level tools of this step do not import, copy from or open the research parser (`research\scratch\docmodel\tools\ghzparse.py`). McNeel's `GrasshopperIO.dll` is loaded from the Rhino 9 install by path, on known-good fixtures only, never copied; its `Value.DeserializeObject` is never called. Oracle output is kept apart in `oracle-out\` so step 3 can decide who may read it (PL-3).
- **GC-11. Disposable Rhino.** The type census, cycles, manifest cases, and any case that may raise a window run in a Rhino 9 started for that case, with no other document, under `watchdog.ps1`. The census never solves a document. "Never solved" does not constrain what a constructor does, which is why the process is disposable and traced.
- **GC-12.** A probe never blocks Rhino's UI thread: wait for GH2 tasks with a loop around `Rhino.RhinoApp.Wait()`. Objects enumerated from interface-typed collections are unwrapped with `obj.__implementation__` before anything is set on them, and every "set" is proved by an independent read (save and reopen).
- **GC-13.** Removing Grasshopper 1 documents and clearing `RhinoDoc.Modified` before closing (to avoid the save dialog) is done **only** in a Rhino process this run started, never in a session that was already open.
- **GC-14.** The probe does not change firewall, permission or other system settings. Network use is detected, not prevented (Task 2).
- **GC-16. Deadlines from measurement.** Task 3 measures how long a cold start of Rhino 9 takes until `rhino_ping` answers and P-0's load has finished, three times. Every watchdog deadline is that time's worst case plus the case's own budget, so a slow start is not taken for a hang. Before Task 11 and before Task 12's replay, the number of disposable Rhino starts and the expected wall-clock time are worked out from it and told to the owner.
- **GC-15.** Codex CLI ("Astra") is a read-only reviewer: `sandbox_mode="read-only"`, never write or relaxed-sandbox permissions.

## What each observer can and cannot answer

| Observer | Answers | Does not answer |
|---|---|---|
| **File trace** (kernel file events with process id, started by the owner in an elevated terminal — Task 2) | Which process opened, read, wrote, renamed or deleted which path, when, relative to marker files the probe creates | Reads served from memory or a cache; anything while events were lost |
| **Tripwire** (`hold.ps1` denying a share mode) | That an access incompatible with the hold was refused, if GH2 reports the refusal | Which process tried; whether GH2 swallowed the refusal, chose another file, or used a cache |
| **Demanded trace line** (a script in the provider that feeds its `Shout` and appends a line with UTC time, solution id and a run nonce) | That the provider's script ran, when, in which solution | Whether the provider file was opened without being solved |
| **Off-branch trace line** (a script wired to nothing) | Whether a component that feeds nothing ran — only after a calibration case shows it writes its line in a direct solve of the provider | Anything about file opens |
| **Marker value** (each provider publishes a different number) | Which content contributed to a result — only on fresh paths, with no earlier output, fallback or cache in play | Whether a file was read again or served from memory, by itself |
| **Oracle** (McNeel's reading library) | What is stored in a file, by named item | What GH2 does with it |
| **`gh2-reopen`** (`report()` on a new open) | What GH2 itself says about a saved file | Stored things GH2's interface does not expose |
| **Window watch + watchdog** | That a new top-level window of the Rhino process appeared, or that a call did not return by its deadline | Whether a window is modal; why a call hung with no window |

Where the file trace is not available, every question in its "Answers" column is `could-not-be-measured: needs an attributed file trace`. No other observer is substituted for it.

## Review Focus

- **RF-1. An open is attributed to GH2 without a process id.** Expected: only the file trace attributes; its calibration shows the right process id for a helper's open, a Rhino open, a metadata-only open and a content read, and reports lost events. Pinned in Task 2.
- **RF-2. A check that cannot fail.** Expected: the two-record comparison is shown to report an injected mismatch; each window, watchdog and listener control produces its positive signal from the same process and route the real case uses. Pinned in Tasks 1, 3 and 4.
- **RF-3. Warm state decides the answer.** Expected: every "when is it read" case runs cold (first use in a Rhino started for it) and warm, on fresh paths with a run nonce, and the record says which. Pinned in Task 8.
- **RF-4. A hang with no window.** Expected: the watchdog's deadline is unconditional; the external progress file names the unit in flight; a windowless timeout is recorded as "hang, cause unknown", never as "no dialog". Pinned in Task 1 and used in Tasks 7, 8, 11.
- **RF-5. One instance stands for a type; one writer stands for a type's storage.** Expected: nothing is classed "declares no location" from a default instance, and nothing is called closed by inheritance; the census reports coverage and a sensitivity estimate, with its misses on the known types stated first. Pinned in Task 7.

---

## File Structure

All under `C:\UDEV\Rook\artifacts\rhino9-gh2\step1a\`:

| Path | Responsibility |
|---|---|
| `README.md` | How to start Rhino 9 and run a case; index; status table of the probes |
| `lib\harness.py` | `run()`; environment record; one JSON record per case, never overwritten; marker files; progress file |
| `lib\gh2api.py` | The only place GH2's interface is called for building, saving, opening and solving documents |
| `tools\hold.ps1` | Separate process holding a file, a folder, or a junction itself, with a given share mode; logs file identities |
| `tools\mutate.ps1` | Separate process that attempts one change (rewrite, delete, rename, re-point a junction, create a file) at a barrier and logs the result |
| `tools\watchdog.ps1` | Separate process: deadline, window list, verified termination of the Rhino it was given |
| `tools\filetrace.ps1`, `tools\filetrace_read.py` | Start/stop the kernel file trace (elevated, run by the owner); turn it into per-process events between markers |
| `tools\listener.ps1` | Loopback HTTP listener that logs requests with a token |
| `tools\zipsurvey.py` | Container facts only: zip entries, sizes, CRCs, bytes of the `version` entry |
| `tools\bytediff.py` | Coarse byte comparison of two files' entries: equal or not, first and last differing offset, lengths |
| `tools\oracle\` | .NET 8 console program: McNeel's `GrasshopperIO` reads a file and prints its node tree as JSON; `treediff` mode compares two trees by named item |
| `tools\selftest.py`, `tools\selftest.ps1` | Tests of the tools above, each shown able to fail |
| `generator\fixtures.py` | The positive fixtures of F-3, each with its two records |
| `generator\census.py` | One default instance of every catalogue type, saved unsolved |
| `probes\p00_state.py` … `probes\p14_live.py` | One module per probe of design 7.1 |
| `fixtures\gen\<gh2-build>\`, `fixtures\pairs\<rule>\`, `fixtures\negative\`, `fixtures\census\<gh2-build>\` | Generated positives; one-change pairs; files not written by GH2; one file per type |
| `scratch\<case>-<nonce>\{root-in,root-out}\` | Disposable working folders (GC-3) |
| `oracle-out\`, `trace-out\`, `out\run-<process start UTC>-pid<pid>\` | Oracle dumps; file-trace extracts; case records |
| `report\` | `step1a-report.md`, `examined-types-table.v0.json`, `test-file-classes.json`, `usage-ranking.json`, `census-summary.md`, `stop-conditions.md` |

Owner's hand-saved files: `C:\UDEV\Rook\artifacts\rhino9-gh2\fixtures-hand\` (design appendix).

`artifacts\rhino9-gh2\probes\gh2_probes.py` is **not modified** (ledger rows cite its hash). Its helpers are the pattern to follow, with one correction: its `open_doc` builds `DocumentIO(None, False, False, False, False)`, and the constructor's flags are `(document, trackFiles, reportErrors, retainRoot, resolvePlugins)` [STATIC]. So every earlier probe opened with `resolvePlugins=false`. Here the flags are explicit and recorded.

### The case record

```json
{
  "probe": "p06_holding", "case": "open-held-deny-write",
  "run_id": "run-20261123T091500Z-pid4242", "nonce": "k3f9",
  "script_sha256": {"lib/harness.py": "…", "lib/gh2api.py": "…", "probes/p06_holding.py": "…"},
  "env": {"utc": "…", "pid": 4242, "process_start_utc": "…", "exe": "…", "rhino": "…",
          "grasshopper2_version": "…", "grasshopper2_mvid": "…", "plugin_set_sha256": "…"},
  "state": "cold | warm", "io_flags": {"trackFiles": false, "reportErrors": false, "retainRoot": false, "resolvePlugins": false},
  "question": "one sentence",
  "rules_out": "the wrong explanation this case is able to rule out",
  "observer": "file-trace | tripwire | demanded-trace | off-branch-trace | marker-value | oracle | gh2-reopen | window-watch | http-listener",
  "control": {"what": "…", "observed": "…", "showed_the_effect": true},
  "observed": {},
  "outcome": "measured | could-not-be-measured | deferred-to-1b | error",
  "answer": "one sentence that says no more than `observed`",
  "evidence_files": ["helper logs, trace extracts, dumps, fixtures"]
}
```

A case whose control did not show the effect has `outcome: "could-not-be-measured"`, whatever `observed` holds. A record whose `plugin_set_sha256` differs from P-0's says so and is not compared with the others.

---

### Task 1: Harness, helper processes, byte tools

**Files:** Create `lib\harness.py`, `tools\hold.ps1`, `tools\mutate.ps1`, `tools\watchdog.ps1`, `tools\listener.ps1`, `tools\zipsurvey.py`, `tools\bytediff.py`, `tools\selftest.py`, `tools\selftest.ps1`, `README.md`.

**Interfaces — produces:**
- `lib\harness.py`, loaded in Rhino with `exec(open(r"…\step1a\lib\harness.py", encoding="utf-8").read())`:
  - `run(probe: str, case: str = "*", state: str = "warm") -> list[dict]` — loads `probes\<probe>.py`, runs the named case or all, writes `out\<run_id>\<probe>.<case>[-n].json`, prints each path. Each probe module defines `CASES: dict[str, Callable[[dict], None]]`. An exception is recorded with its text.
  - `scratch(rec) -> tuple[str, str]` — creates `scratch\<case>-<nonce>\root-in` and `root-out`, returns both paths.
  - `marker(rec, label: str)` — creates and deletes a file `scratch\…\m-<nonce>-<label>` (an event in the file trace that brackets an operation).
  - `progress(rec, unit: str)` — rewrites `out\<run_id>\progress.json` with the case and unit in flight **before** the unit starts.
  - `env()`, `pump(seconds)`, `wait_task(task, timeout=30.0)`, `self_opens: list` (every path the harness itself opened, with UTC time).
- Helpers, started **by the executor's shell, never by Rhino**. Each writes `ready.json` into `-Flag <dir>` when in place, stops when a file `stop` appears there or after `-MaxSeconds`, and writes one JSON log there:
  - `hold.ps1 -Path <p> -Mode DenyAll|DenyRead|DenyWriteDelete|DenyDelete|DirTarget|DirJunction -Flag <dir> [-MaxSeconds 120]`. `DirTarget` opens the folder a path resolves to; `DirJunction` opens the junction itself (reparse point, not followed). Log: `{path, mode, holder_pid, acquired_utc, released_utc, volume_serial, file_id, sha256_at_acquire, sha256_at_release, error}`.
  - `mutate.ps1 -Action Rewrite|Delete|Rename|Repoint|Create -Path <p> [-To <p>] [-Content <file>] -WaitFor <barrier file> -Flag <dir>` — waits for the barrier file to exist, attempts the one action, logs `{action, attempted_utc, succeeded, error, file_id_before, file_id_after}`.
  - `watchdog.ps1 -ProcessId <pid> -ProcessStartUtc <t> -Exe <path> -DeadlineSeconds <n> -Progress <progress.json> -Flag <dir>` — records the process's top-level windows at start (`EnumWindows`, read-only) and every 250 ms; if `done` is not written to `-Flag` by the deadline it copies `progress.json` and its window log aside, confirms that the process with that id still has that start time and executable, and ends it. Log: `{pid, baseline_windows, new_windows: [{utc, hwnd, title, class}], deadline_hit, terminated, progress_at_deadline}`. It never ends a process whose start time or executable differ.
  - `listener.ps1 -Port <p> -Token <t> -Flag <dir>` — answers `http://127.0.0.1:<p>/…` with a small PNG and logs `{utc, path, token_ok}` per request.
- `zipsurvey.py <file-or-folder> [--out <json>]` → per file `{path, size, sha256, entries: [{name, compressed, uncompressed, crc32}], version_entry_hex, duplicate_names}`.
- `bytediff.py <a> <b> [--out <json>]` → per entry name `{only_in, equal, sizes: [a, b], first_diff, last_diff}` on uncompressed bytes. Coarse by design: it says whether and roughly where two entries differ, never how many separate changes there are (R7-09); the named-item comparison is the oracle's `treediff` (Task 3).

- [ ] **Step 1: `tools\selftest.py`, failing first.** (a) `zipsurvey` on a zip built with `zipfile` holding `version`, `Document.root`, `Requirements.root` reports exactly those names, sizes, CRCs; `duplicate_names` true for a zip written with one name twice. (b) `bytediff` on two zips whose `Document.root` differs in one byte at offset 17: that entry `equal: false, first_diff: 17, last_diff: 17`; the others `equal: true`. Run → FAIL. Implement both tools. Run → PASS. Change the expected offset to 18, see FAIL, restore.
- [ ] **Step 2: `tools\selftest.ps1`, failing first**, each on files it creates under a temp folder: (a) `hold DenyAll`: a read-open by a second process fails with a sharing violation; without the hold it succeeds. (b) `DenyRead`: read-open fails, write-open succeeds. (c) `DenyWriteDelete`: read succeeds; rewrite, delete, rename each fail; each succeeds without the hold. (d) `DirJunction` and `DirTarget` on a junction `j` → `a`: the log's `file_id` equals the junction's own id in the first and `a`'s id in the second. (e) `mutate` does nothing until its barrier file exists, then logs one attempt. (f) `watchdog` given a PowerShell child that creates a visible window from **its own process** after 2 s logs that window under `new_windows`; given a child that sleeps past the deadline with no window, logs `deadline_hit: true, terminated: true, new_windows: []`; given a wrong start time, refuses to terminate. (g) `listener`: a request with the token is logged `token_ok: true`; one without, `false`. Run → FAIL. Implement the helpers (`Add-Type` P/Invoke for `CreateFile`, `GetFileInformationByHandle`, `EnumWindows`). Run → PASS.
- [ ] **Step 3: Implement `lib\harness.py`.** Check in Rhino 9 (Task 3 starts it): a probe module whose one case raises produces `outcome: "error"` with the exception text; running it twice produces `…-2.json` and leaves the first file's SHA-256 unchanged; `progress.json` names the unit before the unit runs.
- [ ] **Step 4: Write `README.md`**: the run line, the helper lines, the folder index.

### Task 2: The file trace — the only observer that says who opened what

**Files:** Create `tools\filetrace.ps1`, `tools\filetrace_read.py`, `probes\p_trace_calibration.py`.

This shell is not elevated and the account is not in "Performance Log Users" (checked 2026-11-22), so a kernel file trace has to be started by the owner. **Ask the owner once, before Task 4:** open an elevated PowerShell and run the start line; run the stop line when told. It uses Windows' own `logman`; nothing is downloaded or installed, and no setting is left changed after the stop. The calibration below needs a bound Rhino 9 and the harness, so Task 3 Steps 1–5 are done first.

**Interfaces — produces:**
- `filetrace.ps1 -Start -Block <name>` / `-Stop` (elevated): a trace session `rook-step1a` on the provider `Microsoft-Windows-Kernel-File` (create, read, write, rename, delete, close, with file names) and `Microsoft-Windows-Kernel-Network` (connections), written to `trace-out\<name>.etl`.
- **Traces are short, one per block of cases, never one long session** (this provider fires for every process on the machine; a trace left on for an hour grows to gigabytes, loses events and makes `tracerpt` crawl). Blocks: calibration; Task 4; Task 7 Part A; the census; Task 8 cold; Task 8 warm; Task 9; and the same again in the replay. So that the owner does not have to start and stop each one by hand, `filetrace.ps1 -Serve` is the offered way: **one** elevated line, left running, that starts a session when a file `start-<name>` appears in `trace-out\ctl\`, stops it on `stop-<name>`, and exits on `quit` or Ctrl+C. It does nothing else: it accepts only names matching `^[a-z0-9-]{1,40}$`, writes only under `trace-out\`, and takes no other command. The owner may instead run `-Start` / `-Stop` by hand per block.
- `filetrace_read.py <etl> --pid <rhino pid> --under <scratch path> [--out <json>]` (uses `tracerpt` to turn the trace into text first) → `{events_lost, markers: [{utc, label}], file_events: [{utc, pid, op, path, status}], network_events: [{utc, pid, remote}]}`, with `file_events` limited to paths under `--under` and split by the probe's marker files.

- [ ] **Step 1: Calibration, with the trace running** (`p_trace_calibration`), each bracketed by `marker()`: a helper process reads a scratch file's contents; Rhino's Python reads another; Rhino asks only for a third file's attributes; Rhino writes a fourth; Rhino renames a fifth; nothing touches a sixth for 10 s. Expected extract: each event under the right process id with the right operation; the attribute-only case shows no content read; the sixth file shows no event (if it does, record which process — indexer, antivirus — and keep that as the machine's background). `events_lost` is 0; if not, repeat with a larger buffer, and if events are still lost the trace is not qualified. From this 60 s trace also record: events per second, `.etl` bytes per minute, and how long `tracerpt` takes. Set the longest block from those numbers (an `.etl` under 500 MB and a `tracerpt` run under two minutes); a block that would run longer is split. Every later block checks `events_lost`; a block that lost events is repeated, not used.
- [ ] **Step 2: Network baseline.** With the trace on and Rhino 9 idle for 60 s after start-up, list connections by the Rhino process. This is the baseline against which Tasks 7 and 8 report "connections during the case".
- [ ] **Step 3: Record the outcome** in `README.md`: trace qualified / not qualified / not available. If the owner prefers not to run it, or it does not qualify, every case that names `file-trace` as its observer is recorded `could-not-be-measured: needs an attributed file trace`, and the report says which answers that leaves open — above all whether GH2's open reads a provider (A-6's "repair open") and the junction-swap interval.
- [ ] **Step 4: Network stays on** (GC-14). When this plan is run from a Claude session, cutting the network would cut the session off as well, so connections by the Rhino process during the census and the image cases are reported against the baseline of Step 2 and not prevented. The report says so.

### Task 3: P-0 — a known starting state; the oracle; the minimal fixtures

**Files:** Create `probes\p00_state.py`, `lib\gh2api.py`, `tools\oracle\Oracle.csproj`, `tools\oracle\Program.cs`, `generator\fixtures.py` (minimal set), `probes\p01_fixtures.py`.

**Interfaces — produces:**
- `lib\gh2api.py` (GH2 member names are looked up with `python.exe -I artifacts\rhino9-gh2\api-graph\q.py`, public members only):
  - `ensure_gh2(load_plugins: bool) -> dict` → `{plugins_before, plugins_after, types_before, types_after}`; `plugin_set_sha256() -> str` (hash of the sorted loaded GH2 plug-in assembly paths with their MVIDs).
  - `new_doc()`, `add(doc, type_name_or_id, name=None)` (raw add, unwrapped, no solve), `wire(doc, src_param, dst_param)`.
  - `save(doc, path, contents: int) -> bool` — `contents` is GH2's `FileContents`: `Objects=1, SelectedObjects=2, Undo=4, Plugins=8, Canvas=16, Viewport=32, CustomValues=64, NamedViews=128, Projection=256, Animations=512, Minimal=9, Small=713, All=1021`.
  - `open_file(path, track_files=False, report_errors=False, retain_root=False, resolve_plugins=False, on_document=None) -> Document` — GH2's ordinary open, not shown in the editor; the flags go into the record; `on_document` is passed as the callback `DocumentIO.Open` accepts.
  - `solve(doc, timeout=30.0) -> dict` (solution id, phase, events); `report(doc) -> dict` — objects (id, type id, type name, user name), wires with both endpoints, slider values, and for each `Listen`, `Shout`, "Data From File", "Data To File", image sampler and cluster the settings GH2 exposes.
- `tools\oracle`: `oracle.exe dump <file.ghz> --out <json>` → `{file_sha256, format_version, entries, tree}` with `node = {name, index, items: [{name, index, type, value}], nodes: [node]}`; integers as integers, strings as strings, floating point as the hex of the stored bytes, byte arrays as `{length, sha256}`, serialised objects as `{opaque: true, length}`. `oracle.exe treediff <a.json> <b.json>` → `[{path: "node/…/item[index]", a, b}]` for items that differ, appear or disappear. It references `GrasshopperIO.dll` in the Rhino 9 install by path without copying it and exits non-zero with the exception text on failure.
- `generator\fixtures.py`: `FIXTURES: dict[str, Callable[[str], dict]]`; `make(fixture_id="*") -> list[dict]` writes `fixtures\gen\<build>\<id>\….ghz` and `<id>.record.json` = `{"set", "reopened", "differences", "files": [{path, sha256}]}`, where `reopened` is `report(open_file(path))` on a new document after the builder's document is discarded. A form that cannot be produced returns `{"unsupported": "<what was tried and what happened>"}`.

- [ ] **Step 1: Start Rhino 9** (plain start, no file); `rhino_sessions` → `rhino_set_active_instance` → `rhino_ping`; then GC-4's in-process check.
- [ ] **Step 2: P-0 `before-load`.** With the Grasshopper2 plug-in loaded but `PluginServer.LoadAllScopedPlugins()` not called: loaded GH2 plug-ins (name, assembly path, version, MVID) and the registered type count. Control: the count is smaller than after the load.
- [ ] **Step 3: P-0 `after-load`.** Load; list again. For each assembly: path, whether it is under the Rhino 9 install, and its Authenticode signer. **A path under the install is not authorship**: the column is "shipped in the Rhino 9 install", and a type counts as McNeel's only where the assembly is also signed by McNeel. **If any GH2 plug-in from outside the install is loaded, stop and tell the owner** — its load code has already run, and 1a's results would be limited to a set that includes it.
- [ ] **Step 4: P-0 `catalogue`.** For every proxy in `ObjectProxies.Proxies`: type name, type id, plug-in, assembly, shipped/signed flags, hidden, obsolete → `report\catalogue.<build>.json`. Record the count of McNeel types (the owner's figure is 1,561; report what is measured).
- [ ] **Step 4a: Cold-start time (GC-16).** Close and start Rhino 9 three times; record seconds from process start to `rhino_ping` answering and to P-0's load finishing. Write the worst case into `README.md`.
- [ ] **Step 5: State in the record:** results of 1a are limited to this set; the inventory was taken after the load and does not approve it; qualifying a library load is 1b's.
- [ ] **Step 6: Oracle, failing first.** `selftest.ps1` gains: `oracle.exe dump` on a missing file and on a text file renamed `.ghz` exits non-zero with a message; on one shipped example exits 0 with `format_version` and a non-empty `tree`; `treediff` of a dump against itself is `[]`. Run → FAIL; `dotnet build -c Release`; run → PASS.
- [ ] **Step 7: Minimal fixtures:** `empty`, `plain` (slider → component → panel), and the pair `prov-v1` (slider → demanded script → `Shout` named `Spacing`, publishing 1, with the demanded trace line) / `cons` (`Listen` named `Spacing` → panel). `differences == []` for object count, wire endpoints and the slider value.
- [ ] **Step 8: RF-2 — the comparison can fail.** After `plain` is made, alter its `set` record by hand in a copy (slider 7 → 9) and re-run the comparison only: `differences` must name the slider value. If it is empty, fix `report()` before going on.
- [ ] **Step 9: The oracle sees a known change.** Save `plain` from one document with the slider at 7 and at 8: `treediff` shows exactly one item. Save it three times with no change: `treediff` lists the items that vary anyway (record them as `varies_without_change`).

### Task 4: P-6 and P-7 — holding, and the other way in (the stop-condition probes)

**Files:** Create `probes\p06_holding.py`, `probes\p07_reader_ctor.py`, `report\stop-conditions.md`.

**Consumes:** Task 1 helpers, Task 2 trace, Task 3 `gh2api` and minimal fixtures. **Produces:** the answers SC-1 and SC-2 depend on.

**The barrier pattern** (so held and unheld runs have the same order of events, R7-05): a provider `gate` whose demanded script appends `waiting <utc> <solution id>` to its trace, then waits (polling, at most 20 s) for a barrier file, then appends `released`. `mutate.ps1` waits for the `waiting` line, attempts its change, then creates the barrier file. The same sequence runs with and without the hold. Whether another provider is resolved before or after `gate` runs is **not assumed** — the file trace shows it, and without the trace the case says "interval not established".

Every case records the `file_id` of each provider before and after, and the file the trace shows Rhino opening.

| Case | Hold | GH2 does | `mutate` attempts, at the barrier | Records |
|---|---|---|---|---|
| `open-share-modes` | `plain` held in turn with `DenyDelete`, `DenyWriteDelete`, `DenyRead`, `DenyAll` | open | — | Which holds GH2's open tolerates. (`DenyAll` failing shows only that some access was refused; `DenyRead` separates "needs to read" from "needs to write") |
| `open-held-rewrite` / `-delete` / `-rename` (three cases, each with its unheld twin) | `plain`, strongest hold the first case showed open tolerates | open | the one change, before the open | Open result; whether the change failed held and succeeded unheld |
| `solve-held-rewrite` / `-delete` / `-rename` (each with its unheld twin) | `cons`, `gate`, `prov-v1` | open `cons` (reads `gate` and `prov-v1`), solve | the one change to `prov-v1`, at the barrier | Value received; which file Rhino opened and when (trace); whether the change failed held and succeeded unheld |
| `folder-rename` (held / unheld) | the provider's folder, `DirTarget` | as above | rename the folder | Whether a held folder handle prevents the rename; what GH2 read |
| `junction-swap-before-open` (unheld only: the control for the next two) | — | `cons` reaches `prov` through junction `j` → `dirA` (publishes 1); re-point to `dirB` (publishes 2) before the open | — | Value; file id opened |
| `junction-swap-at-barrier` (held twice: `DirJunction`, then `DirTarget`; and unheld) | as named | open, solve | re-point `j`, at the barrier | Whether each kind of hold stops the re-point; which target was read; the interval from the trace |
| `empty-place` (held / unheld) | parent folder of a missing higher-preference provider path, `DirTarget` | open `cons`, solve | create a file at the empty place, at the barrier | Whether a handle on the parent keeps the place empty (changing permissions is not tried — GC-14 — and is recorded as a rejected mechanism) |
| `write-target` (unheld first, then held) | the target of a `Shout` with streaming, seeded with known bytes, `DenyWriteDelete` | solve | — | Unheld: the solve changes the seeded file (if it does not, the case is not measurable). Held: fault, message or silent skip. Noted: holding an output changes the behaviour being measured |

- [ ] **Step 1: Build `gate`, `dirA`, `dirB` and the layouts** under `scratch\`, each provider publishing a different number.
- [ ] **Step 2: Run each unheld twin first**; it is the control. If the change does not take effect unheld, the held case is `could-not-be-measured`.
- [ ] **Step 3: Run the held cases.** Helper started from the shell → `ready.json` → case through `rhino_execute` → `stop` → logs attached; trace extract attached.
- [ ] **Step 4: Scope line in every record:** "an ordinary solve started by this probe that ran to completion; cancelled and superseded solves and edits by someone else are step 1b's."

P-7 — a document built by GH2's public constructor from a reader over bytes, beside an ordinary open of the same file:

| Case | Compared |
|---|---|
| `ctor-vs-open` | `report()` of both |
| `ctor-registration` | Known to GH2's document list; path, name, `Identity`, `Modified`; what path hint, if any, the constructor route was given |
| `ctor-undo` | An edit undone in each |
| `ctor-dependencies` | `cons` both ways, solved: does each reach its provider; from which folder is a relative path resolved when the document has no path |
| `ctor-source-gone` | Bytes read by the harness beforehand; then the source file held `DenyAll`. Constructor route: succeeds or not. Ordinary open of the same held file: must fail (the control). Trace: no open of the source by Rhino during the constructor route |
| `ctor-plugins-met` | `plain` saved with `Plugins` in `contents` (a manifest this machine satisfies): handled the same way in both |

- [ ] **Step 5: Run P-7's cases.**
- [ ] **Step 6: `report\stop-conditions.md`, first version.** SC-1: can GH2 open a file whose bytes and path are held; if not, is the constructor route usable. SC-2: can inputs be held through a solve. Each: met / not met / not measured, with records. **SC-1 stays provisional** until the constructor route has also been through Task 11's manifest cases. **Checkpoint: report `stop-conditions.md` to the owner here in every case, and go on to Tasks 5–12 on their word.** If no hold that GH2's open tolerates stops the changes and the constructor route is not usable, the report says that Rook's GH2 open may not be buildable under the "refuse" decision (design RK-5) and what Tasks 5–12 would still be worth.

### Task 5: The full F-3 fixtures, and P-12 — the oracle on them

**Files:** Extend `generator\fixtures.py`; create `probes\p12_oracle.py`, `report\test-file-classes.json`.

| Id | Contents |
|---|---|
| `vt-<type>` (×17) | One file per container value type, the value carried by a custom value or by a component setting that naturally holds it |
| `listen-none`; `listen-abs`, `listen-rel`, `listen-both`, `listen-both-differ` | No file; absolute only; relative only; both to one file; both to **different existing** providers publishing different numbers |
| `listen-slot-a` … `-d`; `listen-active-local`, `-a` … `-d` | Each file slot filled in turn; each active-slot setting |
| `shout-plain`, `shout-stream`, `shout-stream-backup` | `Shout` without and with streaming, and with backup set |
| `dtf-target` | "Data To File" with a target, solved once to make a `.ghdata` file. **Made in a Rhino started for it and then closed**: its solve reaches GH1 interop [STATIC: `DataToFile.TryCreateDataFile` → `Grasshopper1.Instance`], which would change the plug-in set of the process |
| `dff-source-a`, `-b`, `-c` | "Data From File" with each source filled (not solved here) |
| `image-file` | Image sampler with a stored image file |
| `cluster`, `cluster-nested`, `cluster-shared`, `cluster-listen-file`, `cluster-boundary` | A cluster; one in another; two sharing one inner document; a `Listen` with a file inside one; `Listen` and `Shout` at a boundary |
| `manifest-current`, `manifest-none` | Saved with and without `Plugins` in `contents` |
| `nonascii` | Folder `ordner äö`, file `ünïcödé 名前.ghz`, a component and a group renamed likewise, a `Listen` to a provider there |
| `contents-<flag>` (×13) | `plain` plus a cluster and a `Listen`, saved once per `FileContents` value |

- [ ] **Step 1: Build each fixture**, one id at a time; read its record and its oracle dump. The reopened value is the expectation; a difference from what was set is kept as a finding (F-1).
- [ ] **Step 2: `p12_oracle` `all-generated`:** `oracle.exe dump` over every generated file into `oracle-out\`; `zipsurvey.py` over `fixtures\gen\`. Record files read, files refused (with the message), entry-name sets.
- [ ] **Step 3: `report\test-file-classes.json`:** `positive` (ids, paths, hashes), `unsupported` (ids, what was tried), `negative` (filled in Task 11).

### Task 6: P-1 (shipped and hand-saved), P-2, P-13 — the corpus, the container by variation, editor against interface

**Files:** Create `probes\p02_container.py`, `probes\p13_editor.py`, `report\shipped-survey.json`.

**Produces:** `fixtures\pairs\<rule>\{a.ghz, b.ghz, a2.ghz, b2.ghz, pair.json}` with `pair.json = {"rule", "one_change", "treediff_a_b", "treediff_a_a2", "treediff_b_b2", "bytediff_a_b"}` — `a2` and `b2` are unchanged repeat saves of **that** pair's documents, so what varies without a change is measured per pair, not subtracted from another file's layout.

- [ ] **Step 1: Survey the shipped examples in place** with `zipsurvey.py`. Report: count (expected 231), `version` values (expected 230 and 1), entry-name sets (expected `Document.root` + `Requirements.root`; two files with `Plugins.txt`), any other entry name, largest uncompressed entry, highest compression ratio. A number that differs from ledger C30 is reported as a difference.
- [ ] **Step 2: One pair per value type** (`vt-*`): the same document with that one value changed, and where the type allows, changed in length.
- [ ] **Step 3: One pair per structural rule:** one more object; one more wire; a rename (same length; longer; non-ASCII); a second slot filled (an item at another index); a cluster added (a nested node); one `contents` flag more; the manifest present and absent.
- [ ] **Step 4: Hand-saved files (P-13), when delivered.** For each H file: `zipsurvey`, `oracle dump`. Then three files to compare, all with the **same** `contents` value: (i) the hand-saved file; (ii) it opened through the interface and saved; (iii) file (ii) opened and saved again — the control that shows what reopen-and-save changes by itself. Report (i) against (ii) with (ii) against (iii) taken out: entry names and items only the editor writes; anything the oracle refuses. Record the Rhino version the owner reports and what they skipped.
- [ ] **Step 5: If the files are not there**, P-13 is `could-not-be-measured: waiting for the owner's files`; return when they arrive.

### Task 7: P-8 — declared and derived locations; how much A-3 would refuse (the owner's note)

**Files:** Create `probes\p08_locations.py`, `generator\census.py`, `report\usage-ranking.json`, `report\census-summary.md`, `report\examined-types-table.v0.json`.

`examined-types-table.v0.json`, one row per McNeel type id:

```json
{"type_id": "…", "type_name": "…", "gh2_build": "…",
 "class": "1-no-location | 2-stored-location | 3-path-as-input | 4-runs-user-code | unexamined",
 "fields": [{"name": "…", "channel": "store | keyed-bag | child", "value_type": 65536, "presence": "always | optional"}],
 "locations": [{"field": "…", "direction": "read | write", "form": "path | address", "derived": "none | <description>"}],
 "closed": "by-variation | no",
 "witness": ["fixture or pair ids"], "variation": "what was varied",
 "census": {"store_declared_by": "…", "own_storage_code": "none-found | store | explicit-istorable | keyed-bag | attribute-or-helper",
            "default_instance_extra_fields": [], "occurrences_in_shipped": 0, "definitions_in_shipped": 0}}
```

**Part A — the known rows (design F-6), each with fixtures and variation.**

- [ ] **Step 1: `Listen`** — from Task 5's fixtures: where each slot and the active-slot number are stored, both path forms, which items are absent when a slot is empty.
- [ ] **Step 2: `Shout` streaming and the derived backup.** In `root-in\`: stream to `out.txt`, solve; then with backup on, solve twice. Observer: file trace, and a folder listing by a helper before and after each solve. Record the backup folder's name and place and what moved into it. Then put a **junction** where GH2 would create that folder, pointing at `root-out\` (GC-3), and solve: where the old file goes.
- [ ] **Step 3: "Data To File" and "Data From File".** Where the target and the three sources are stored (keyed values `FilePath`, `Overwrite`; `SlotA/B/C`, `ActiveSlot`, `AutoUpdate` [STATIC]); overwrite on and off; each source. **In a Rhino started for it, cold:** loaded plug-ins and assemblies before and after solving each — does it load the Grasshopper 1 plug-in.
- [ ] **Step 4: Image sampler.** A stored file path. A stored address `http://127.0.0.1:<port>/probe.png?t=<token>` with `listener.ps1` running; **no address outside this machine is used**. Control first: a helper fetches that address and the listener logs it with `token_ok: true`. Record whether the address is accepted, stored, and fetched on solve; and any connection by Rhino beyond the baseline (Task 2).
- [ ] **Step 5: Path-as-input types** (Read 3dm, Read Text, Import Coordinates, Write Text, Export Coordinates): one instance fed a path by a panel and one fed nothing; `treediff` shows whether anything of the path is in the component's own stored items.
- [ ] **Step 6: Vary every setting each of these exposes** through its public interface, one at a time from a base file (pairs under `fixtures\pairs\p08-<type>-<setting>\`). A row is `closed: "by-variation"` only where every exposed setting was varied and the items seen are listed with `always` / `optional`.

**Part B — what A-3 would refuse, measured on real definitions first (R7-06).**

- [ ] **Step 7: Usage ranking.** `oracle.exe dump` over the 231 shipped examples in place (and the hand-saved files when present): for each file the type ids of its objects, nested clusters included. Write `usage-ranking.json`: per type — occurrences and number of definitions it appears in; per definition — its distinct types. Then compute, for a given set of examined types, **the share of whole definitions A-3 would refuse** (a definition is refused if any one of its McNeel types is unexamined). Report it for: (a) the table after Part A; (b) the table plus the top 10, 25, 50, 100 types by definitions unlocked, chosen greedily; (c) every type that `own_storage_code: none-found` (Step 9) — the sensitivity estimate. The curve in (b) is the answer to "how many can realistically be closed": it says how few families need examining to unblock most definitions.

**Part C — the census (a sensitivity estimate, not a closure).**

What is known beforehand [STATIC, `artifacts\rhino9-gh2\research\store-census-lead\` and `review\astra-round7-check.out.txt` — what the code can do; an absence there is not proof]: a GH2 object can put something in a file by more than one route — its own `Store(GrasshopperIO.IWriter)`; an explicit `IStorable.Store` (for example `CyclesShader`); the keyed bag every object carries (`DocumentObject.CustomValues`), written from its own code ("Data To File" inherits `Store` and keeps its path there), from an attribute type (`HistogramAttributes`) or from a helper; and children its base class stores for it (`Component.Store` writes its parameters and pins as storable children). The reading side matters as well: "Data From File"'s constructor renames older keys. In the fourteen component assemblies (about 1,450 types with a reader constructor) 14 types declare `Store` and about 77 touch the keyed bag in their own code. **So "declares no `Store`" does not mean "stores nothing of its own", and this task does not claim it does.**

- [ ] **Step 8: RF-5 first.** Before any result, `census-summary.md` opens with: applied to the types of Part A, which of them a default instance reveals as storing a location, and which it misses.
- [ ] **Step 9: Run the census** in a disposable Rhino (GC-11), watchdog and file trace on, 100 types per `rhino_execute`, `progress()` naming each type before it is created: a new document, one raw add, **no solve**, save to `fixtures\census\<build>\<type_id>.ghz`. A batch that hits the deadline is re-run one type per process to name the type; that type is recorded with the window title or "hang, cause unknown". Record, per type: `store_declared_by` (reflection); `own_storage_code` from the API graph across the routes listed above (STATIC); keys in the default instance's keyed bag; `oracle dump` items; items beyond those every type sharing its `store_declared_by` has (a group of one is marked uninformative); any item of the path value type or holding a non-empty string that parses as a path or address. Report any file Rhino wrote outside `scratch\` and any connection beyond baseline during the census.
- [ ] **Step 10: `census-summary.md`.** Counts, plain and weighted by definitions in the shipped examples — a type is counted once, in the first group it fits: **N3** a path-typed or path-like item in a default instance; **N4** could not be instantiated, saved or read; **N2** some storage code of its own by any route, or items of its own; **N1** none of these found. Then, in these words: N1 is an estimate of how many types *might* be shown closed cheaply; it is not a finding that they are. To treat a type as examined because its base is, one would have to show the same effective writer **and** reader, the same child serialisers, no keyed-value access by the type, its attributes or helpers, and no file effect in any supported configuration. 1a does not show that for any type.
- [ ] **Step 11: One live check of the keyed-bag route, and its limits.** Control: "Data To File" with its real `FilePath` key, valid input and a writable target in `root-in\` — solving changes the target's bytes. Case: one N1 type with an unknown key holding a path in `root-in\` — solve; the trace shows no open of that path. The record says this is one key on one instance and establishes nothing about other keys, children or modes.
- [ ] **Step 12: `examined-types-table.v0.json`.** Rows from Part A as examined where Step 6 closed them; script components class 4; every other McNeel type `class: "unexamined"`, `closed: "no"`, with its `census` block and usage numbers.
- [ ] **Step 13: The owner's question, answered in the summary's last paragraph:** of the shipped definitions, the share A-3 would refuse with the table as it stands; the number of type families that would have to be examined to bring that under a half, a tenth, and to zero; and what examining one family costs, taken from Part A's actual effort.

### Task 8: P-5 and P-4 — when providers are read; chains and their limits

**Files:** Create `probes\p05_when_read.py`, `probes\p04_chains.py`.

Rules: the harness does not open, hash or stat a provider between markers (`self_opens` shows none). Every case uses fresh copies of its fixtures under a new nonce, so no earlier output or cache entry can be mistaken for this run's. Each sequence runs **cold** (first use in a Rhino started for it, after P-0's load) and **warm**. The provider has two scripts: the **demanded** one feeding its `Shout`, and an **off-branch** one wired to nothing; each appends `<utc> <solution id> <nonce>` to its own trace file. Solution events are watched from before `Open` begins, by subscribing inside the `on_document` callback if GH2 invokes it before the open completes (recorded either way).

GH2 keeps a per-file cache of what providers publish [STATIC: `ResolveDependency` looks in a map of harvests before harvesting]. The cases below are built to see it.

| Case | Sequence | Observer → answers |
|---|---|---|
| `calibrate-off-branch` | Solve the provider by itself | Off-branch trace: does a component that feeds nothing run in a direct solve. If not, `whole-provider` below cannot be read |
| `open-only-healthy` | Open `cons` (provider present); pump 10 s; no solve asked for | File trace: is the provider opened. Events and demanded trace: does anything solve |
| `open-only-broken` | The same with the provider **missing** (the fixture a "repair open" would meet), and again with the provider present but its `Listen` pointing at a missing path while another form exists | The same. This, not the healthy case, is what bears on A-6 |
| `open-flags` | `open-only-broken` with `trackFiles` and `resolvePlugins` each on | Whether a flag changes what the open reads |
| `first-solve` | Solve | Trace: provider opened at solve. Demanded trace: its script ran, with this solve's or its own solution id |
| `second-solve-noop` | Solve again, nothing changed | Events: was there anything to compute (a start with no work raises only "about to start" — ledger). Trace: any re-open |
| `second-solve-forced` | Expire the `Listen`, solve | Trace: re-opened or served from the cache |
| `rewrite-then-forced` | A helper rewrites the provider to publish 2 (outside markers); expire the `Listen`; solve | Marker value with the trace: re-read, or 1 from the cache |
| `rewrite-then-reopen` | Close and reopen `cons` in the same process; solve | Whether the cache outlives the document |

- [ ] **Step 1: Run the calibration**, then the cold sequence in a fresh Rhino 9 (P-0 first), then the warm one.
- [ ] **Step 2: Write the answer on "does GH2's open by itself read a provider or start a solve"** only for the fixture shapes, flags and states tested. Ten quiet seconds on one consumer do not qualify a repair open; the record says what would still have to be shown (other shapes, clusters, 1b's concurrent cases).

P-4 (disposable Rhino for `cycle`, under the watchdog with a 60 s deadline):

| Case | Setup | Records |
|---|---|---|
| `chain-of-three` | `c` reads `b` reads `a` | Values; order of demanded trace lines and their solution ids; files opened |
| `cycle` | `a` reads `b` reads `a` | Message, fault, value or hang; time to settle |
| `provider-fails` | `b`'s demanded script throws | What the consumer receives; its state and messages |
| `whole-provider` | `b` as above with its off-branch script | Whether the off-branch line appears when only `c` is solved (readable only if the calibration passed) |
| `provider-missing-plugin` | Run in Task 11 with the manifest fixtures | — |

- [ ] **Step 3: Run P-4's cases.**

### Task 9: P-3 and P-10 — how paths resolve; how names match

**Files:** Create `probes\p03_paths.py`, `probes\p10_names.py`.

Providers `rel-target` (publishes 10) and `abs-target` (publishes 20). Which file was opened comes from the file trace; the value is the second, weaker sign. Files are moved by a helper, not by GH2. Where a result could come from the cache of Task 8, the case forces an identified recomputation (expire the `Listen`, solve, check the solution id) and says so.

| Case | Setup | Records |
|---|---|---|
| `both-exist-differ` | Relative → `rel-target`, absolute → `abs-target` | File opened; value |
| `only-rel-exists`, `only-abs-exists`, `neither-exists` | Remove one or both | File opened; value or state; messages |
| `consumer-moved` | Consumer moved one folder down | Which form resolves, to what |
| `provider-moved` | `rel-target` moved with the consumer | The same |
| `appears-while-open` | Higher-preference place empty; solve; a helper creates the file there; forced recomputation | Whether GH2 switches without a reopen |
| `in-cluster-relative` | A `Listen` in a cluster with a relative path; distinct providers where it would land from (a) the outer file's folder and (b) the process's current directory, set to a folder under `scratch\` and restored | Which is read |
| `path-forms` | The absolute form as a drive path, `\\?\`, and `\\localhost\c$\`, if the interface accepts them | What is stored; what resolves; what is refused |

- [ ] **Step 1: Build the layouts under `scratch\`; run each case**, cold where the cache could matter.
- [ ] **Step 2: Compare with the documented rule** (an existing relative path, then an existing absolute one): where the measurement agrees and where not.

P-10 — the resolving code can match a name in more than one way [STATIC: a GUID parse, two string comparisons, a wildcard match, and a merge of several results]. Each gets a case:

| Case | `Shout` / `Listen` names | Records |
|---|---|---|
| `exact` | `Spacing` / `Spacing` | Value (control) |
| `case-differs`, `whitespace`, `unicode-forms` | `Spacing`/`spacing`; `Spacing`/` Spacing `; `é` composed/decomposed | Match or not |
| `by-guid` | `Listen` name = the `Shout`'s instance id as text | Match or not |
| `wildcard` | `Listen` name `Spac*`, `*`, `?pacing` | What is received |
| `duplicate-shouts` | Two `Shout`s named `Spacing` publishing 1 and 2 | One, the other, or both merged — and in what order |
| `wildcard-many` | `*` against three `Shout`s | What is merged |
| `no-match`, `empty-name` | `Spacing`/`Other`; empty on one side, on both | State and message |

- [ ] **Step 3: Run P-10's cases.**

### Task 10: P-14 — the live document against its file

**Files:** Create `probes\p14_live.py`.

`EnableSolutions` on GH2's solution server is documented as allowing or disallowing solutions, and "will neither abort nor trigger any solutions" [STATIC, documentation text] — so releasing it is not expected to start one, and the control is not "release → events". It also appears to be process-wide, which the case records.

| Case | Sequence | Answers |
|---|---|---|
| `unsaved-path-edit` | Open `cons`; point its `Listen` elsewhere through the interface; no save | Live report shows the new path; the file's oracle dump shows the old |
| `undo-restores-dependency` | Delete the `Listen` (one undo record); undo | Live report shows it again; the events show whether, and when, a solve was requested |
| `nested-cluster-edit` | Change a `Listen` path inside a nested cluster | Visible in the live report at every level |
| `opened-outside-surrogate` | A copy of `cons` in `root-out\`, opened by GH2's ordinary open **through the interface** | Does the live document give its own file location; what a document with no file reports. Labelled a surrogate: it is not a file a person opened in the editor |
| `opened-by-hand` | Only if the owner is at the machine: they open `h1-plain.ghz` in GH2's editor and leave it open; the probe reads the editor's active document | Its path and identity as the bridge would see them. Otherwise `deferred-to-1b` |
| `edit-unheld` (control), per edit kind that ledger C8 showed starting a solve (slider value; undo and redo of a wired edit) | Quiescent document (no events for 3 s); subscribe; apply the edit | Events show a solve starts by itself. If none does, that edit kind is not a test of holding |
| `edit-held`, same edit kinds | Quiescent; subscribe; `EnableSolutions = false`; apply the edit; run the live inspection to completion; confirm no "started" event in the held interval; `EnableSolutions = true`; pump 3 s (does a solve start by itself?); start an identified solve; verify the state solved is the state inspected | Whether, for this edit and this interval, the produced state can be inspected before any solve of it. Says nothing about other edits, or about a solve already queued when the hold was set |
| `live-vs-file-complete` | For every generated fixture: `report()` after open against its oracle dump | What the file holds that the live report cannot reach, and the reverse |

- [ ] **Step 1: Run the cases**, each on a fresh open.
- [ ] **Step 2: Mark what is 1b's:** cancelled and superseded solves; edits by someone else in flight; a solve queued before a hold.
- [ ] **Step 3: Add SC-5 to `stop-conditions.md`:** per tested edit kind — produced state inspectable before its solve: yes under a hold (with the interval) / yes because Rook composes the result / no / not measured.

### Task 11: P-9 and P-11 — manifests; shared inner documents

**Files:** Create `probes\p09_manifests.py`, `probes\p11_shared.py`; negative files under `fixtures\negative\<id>\{file.ghz, made.json}`.

All of P-9 runs in a disposable Rhino 9 under the watchdog (deadline 60 s per case), one case per process for the cases marked †. The owner is told beforehand that a Rhino 9 window may show a dialog. Nothing is sent to a dialog; the way out is the watchdog ending that process.

- [ ] **Step 1: The positive control for the whole chain (RF-2).** In a disposable Rhino, a case shows a modal dialog of its own from inside the Rhino process (an Eto message box) and does not return. Expected: `watchdog` logs the new window with its title, hits its deadline, confirms the process identity, ends it; `progress_at_deadline` names the case. Then a case that only opens `plain` with `resolve_plugins=True`: no new window, returns in time.

Each case below is run with `resolve_plugins` false and true, through the ordinary open and through the constructor route of Task 4, and records: what the open returns, `report()`, what GH2's manifest-related interface says, new windows, deadline hit or not.

| Case | File | How made |
|---|---|---|
| `current`, `none` | `manifest-current`, `manifest-none` | Generated |
| `older-form` | A shipped file with `Plugins.txt` | In place |
| `both-forms-agree` † | `manifest-current`'s entries plus a `Plugins.txt` naming **the same** requirements (checked first: the oracle's reading of `Requirements.root` against the text of `Plugins.txt`); if no agreeing pair can be had, the case is `unsupported` | Zip surgery → negative |
| `conflict` † | Two manifest entries naming different requirements | Zip surgery → negative |
| `manifest-lacks-used-plugin` †, `manifest-names-unused-plugin` † | A file's manifest entry swapped for one from a file with different plug-ins in use | Zip surgery → negative |
| `requirement-unmet` †, `requirement-version` † | In this order: a requirement added through GH2's public interface before saving, if one exists; a shipped example whose manifest this machine does not satisfy, if Task 6 found one; otherwise `deferred-to-1b` | Generated, in place, or deferred |
| `provider-missing-plugin` † | A consumer whose provider has an unmet requirement (needs the row above) | As above |

- [ ] **Step 2: Build the negative files** with `zipfile` — whole entries copied between archives, no byte inside an entry edited — each with `made.json`; add them to `test-file-classes.json`.
- [ ] **Step 3: Run the cases.** After them, **settle SC-1** in `stop-conditions.md`: does the constructor route handle manifests as the ordinary open does.

P-11:

| Case | Setup | Records |
|---|---|---|
| `shared-two-refs` | Two clusters sharing one inner document | Oracle: one stored copy with two references, or two copies. Live: are the two clusters' inner `Document` objects the same object (reference identity) |
| `shared-edit-one` | Edit inside one through the interface; save | Still shared or split; what is stored |
| `shared-scope` | A layout in which a reference would bind to a **different** inner document under "nearest enclosing scope" than under "anywhere in the file" — the same key present at two levels with distinguishable contents — if the public writer can produce it | Which it binds to. If it cannot be produced: scope is `could-not-be-measured`, and what a negative file would need is listed for step 3 |
| `unresolved`, `ambiguous` | Not expected from the public writer: try; else `unsupported`, with the same note | — |
| `built-per-reference` | A cluster referenced 1, 2 and 8 times | Count of distinct inner `Document` objects after open (reference identity). Separately: peak working set and managed heap across three opens each, reported as a range, not as a count |

- [ ] **Step 4: Run P-11's cases.**

### Task 12: The report, the ledger, the replay, and the review

**Files:** Create `report\step1a-report.md`, `artifacts\rhino9-gh2\review\astra-round8-prompt.md`; modify `artifacts\rhino9-gh2\claims-ledger.md` (new rows, continuing its numbering) and `README.md` (status table).

- [ ] **Step 1: Replay.** Re-run every case to its **original schedule** — the same cold or warm state, a disposable Rhino where the first run used one, fresh fixture copies under new nonces — into new `out\run-…` folders. A case whose answer differs between the two runs is reported as unstable, with both records. (One fresh Rhino running every case in a row is not a replay: it turns cold cases warm.)
- [ ] **Step 2: Write `step1a-report.md`:** (1) scope — build, plug-in set, `DocumentIO` flags used, whether the file trace was available and qualified, the network choice, what was not run; (2) one row per case: question, answer, outcome, observer, evidence; (3) per probe P-0 to P-14: what is now established and what is not; (4) stop conditions SC-1 to SC-5; (5) the three classes of test file; (6) the examined-types table v0, the usage curve of Task 7 Step 7, and the census numbers with their limits; (7) editor-saved against interface-saved, or "waiting for the owner's files"; (8) every correction to the design's section 11 table; (9) what step 3 can be planned from, and what step 4a's design must wait for 1b to learn.
- [ ] **Step 3: Ledger rows**, one per measured answer the design relies on: the claim in one sentence, class LIVE, the evidence file, what it does not cover. Unmeasured items go in the ledger's "not established" list.
- [ ] **Step 4: Check the report against the records.** For each sentence in parts 3, 4 and 6, find the record it rests on; the sentence must say no more than `observed`. Fix the sentence, not the record.
- [ ] **Step 5: Astra reads the results.** `astra-round8-prompt.md`: the report, the records folder, the design's 7.1 and section 11, and three questions — which answers claim more than their observation; which controls could not have failed; whether the usage curve and census support what the report says about A-3. Run from `C:\UDEV\Rook`, in the background, read-only:
  `Get-Content artifacts\rhino9-gh2\review\astra-round8-prompt.md -Raw | codex exec resume 01a20310-a2e0-7c52-94e5-e08342074785 -c sandbox_mode='"read-only"' -c model_reasoning_effort='"high"' -o artifacts\rhino9-gh2\review\astra-round8-review.md - *> artifacts\rhino9-gh2\review\astra-round8-log.txt`
  Confirm the log header says `sandbox: read-only`. Verify each finding against the records before changing the report.
- [ ] **Step 6: Hand the report to the owner** with: stop conditions; the A-3 answer; what waits on them (hand-saved files, O-1, O-2, O-3). Step 3 is planned from this report; step 4a's design returns for approval.

---

## What the owner is asked for during this step

- **OW-1.** The six hand-saved files H1–H6 (design appendix), any time before Task 6 Step 4.
- **OW-2.** An elevated PowerShell for the file trace: one line, left running, that starts and stops short traces on request (Task 2) — or a start and a stop line per block by hand. Without it, the questions about who opened which file stay unmeasured.
- **OW-3.** Their word at the checkpoint after Task 4 (stop conditions) before Tasks 5–12 run.
- **OW-4.** To be told before Task 11 runs (a Rhino 9 window may show a dialog; nothing needs doing), and, optionally, to open one file in GH2's editor for Task 10's `opened-by-hand`.

## What this plan does not do

- It builds no reader, no bridge, no tool a user runs, and writes no format description (step 3).
- It does not run step 1b's probes: cancelled and superseded solves, edits by others, McNeel's AI panel, a third-party GH2 plug-in.
- It does not decide that any type is examined by inheritance; it measures how much A-3 would refuse and how few families would change that.
- It does not publish, commit or send anything, and changes no system setting.
