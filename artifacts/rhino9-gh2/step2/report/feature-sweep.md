# Step 2, Tasks 2 and 3 — Rook 1.8.0 in Rhino 9 as staged on this machine (2026-11-24)

Rhino 9.1.26315.13001 on .NET 10.0.15, Rook loaded from the staged package `packages\9.0\Rook\1.8.0\` (the released
`RookNative.rhp` and `net8.0\Rook.rhp`, plus 58 files the 1.8.0 setup does not ship — see note 1). Control: Rhino
8.38.26314.02001, also on .NET 10.0.15, Rook from `8.0\Plug-ins\RookNative\`. One call each; this is a sweep, not a test
of each feature. Evidence: `step2\evidence\smoke\`, `step2\evidence\compat\`.

## Proof of each host (requirement I-4)

| | Rhino 9, process 292632 | Rhino 8, process 182868 |
|---|---|---|
| Ping, session bound to that process id | `pong` | (bound; create answered) |
| Typed create, read back by a script inside | object `s2-proof-r9` found; the script reports process 292632 | object `s2-proof-r8` found; the script reports process 182868 |
| The other host's object | not there | not there |
| Grasshopper 1: slider wired to panel, read inside | slider 7, wire present, panel shows `7` | slider 4, wire present, panel shows `4` |
| Plug-in files, from Rhino's own lookup inside | both under `packages\9.0\Rook\1.8.0\` | both under `8.0\Plug-ins\RookNative\` |
| Watched from outside on another start (`observe.py`) | both modules loaded, 44 Grasshopper routes, ready 6 to 14 s after start | the same, ready after about 20 s |

Not done: the proof with both hosts open at once (ledger A4 has it for a typed create); the three ways the proof must
fail (plan Task 2 step 3).

## The sweep in Rhino 9

| Feature | Result | How it was read | Rhino 8 |
|---|---|---|---|
| RhinoCommon, Rhino.UI, Eto as the companion uses them | 4,301 references checked by McNeel's `Compat.exe` against Rhino 9's three assemblies: all pass, exit 0 (the other 121,918 references are to assemblies not given and are skipped) | `compat\…-vs-rhino9-refs-full.txt`. The tool can report trouble: Rhino 9's `Rhino.UI.dll` against Rhino 8's RhinoCommon gives 1,748 warnings, exit 114 | — |
| Companion callbacks (Grasshopper, viewport, blocks, vision, reconstruction, BIM dispatch) | all registered | live `/capabilities` of the process | — |
| Chat panel | opens; the chat service is started by Rhino 9 from the installed runtime (`%LOCALAPPDATA%\Rook\venv\…python.exe -m rook.agent.chat.service_main … --rhino-process-id 292632`) and answers health with 200 | panel visible from inside; child process list; the service's log | not run |
| RookVision panel | opens | panel visible from inside. Nothing was generated | not run |
| Viewport capture | an image of the box is written | file opened and looked at | same |
| Export to `.3dm` | file written, 55,029 bytes | size only; not opened | not run |
| `chirp_create` | component created with the expected pins; compiles with no error when the input pin is named `brief` | runtime messages read inside | not run |

## Faults seen that are not about Rhino 9

- **V-1 `rhino_viewport` reports the size asked for, not the size written.** Asked 640 × 400; the answer says 640 × 400;
  the file is 500 × 187 in Rhino 9 and 406 × 322 in Rhino 8 — each the size of the view on screen. Same on both hosts.
- **V-2 A Chirp input pin named `text` does not compile**: "A local or parameter named 'text' cannot be declared in this
  scope…". With `brief` it compiles. Seen in Rhino 9 only because it was tried there only; the cause is in the generated
  C#, so Rhino 8 is expected to do the same — not checked.
- **V-3 `rhino_command _Grasshopper`** is still answered with `native_command_bare_no_effect_unverified` although
  Grasshopper opens (known; same on both hosts).

None of the three is step 2's to fix (decision D1: no product change). They are listed for the owner.

## Notes

1. The staged Rhino 9 package (152 files) was copied on 2026-11-21 from this profile's Rhino 8 folder, which holds 194
   files: 93 written by the 1.8.0 setup (its log) and 101 left by earlier development builds. So the sweep ran with
   extra files present. The 93-file set is what Task 4 uses; every DLL `RookNative.rhp` imports is among those 93, in
   Rhino 9 or in Windows (`dumpbin`), but its first load from that exact set is Task 4's to show.
2. Not swept: block tools, image and video generation, 2D-to-3D, RookBIM (needs Revit), the `*_live.py` suites.
3. An unplanned observation: started with an unknown switch, Rhino 9 showed a "File Open Error" window; both Rook
   modules were loaded but the Grasshopper callbacks were not registered while it was up, and Rhino would not close.
   Loaded modules are therefore not the same as ready — the observer requires the callbacks.
