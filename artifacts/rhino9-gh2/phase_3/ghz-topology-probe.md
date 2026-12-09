# Phase 3.0 Empirical `.ghz` & Live Rhino 9 SDK Probe

**Date:** 2026-12-09  
**Workspace:** `c:\repos\Rook-gh2` (branch `feat/gh2-slice3`)  
**Probe Script:** [probe_phase_3_0.py](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/probe_phase_3_0.py)  
**Machine-Readable Report:** [phase-3-0-report.json](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase-3-0-report.json) (`"ALL_PASSED": true`)

---

## 1. Executive Summary & Contract Bug Fixed

1. **R1 `examined-types-table.json` Bug Found & Fixed (`Cluster` input `SortKey`):**
   - Live Rhino 9 saved Fixture B (`phase3_shared_clusters.ghz`) with a `Cluster` wrapping `NumberParameter` at input `0`. On disk, `obj/Parameters/in/i[0]/Nomen` contained `Chapter`, `Info`, `Name`, `Rank`, `Section`, `Slot`, and `__ioid`, omitting `SortKey`.
   - `gh2_document(action="open")` initially refused the file (`examined_field_missing`: `obj/Parameters/in/i[*]/Nomen | SortKey`) because `gh2/contracts/examined-types-table.json` had `"presence": "always"` on `in/i[*]/Nomen/SortKey` even though `out/i[*]/Nomen/SortKey` was already `"presence": "optional"`.
   - Relaxing `obj/Parameters/in/i[*]/Nomen/SortKey` on `Cluster` (`00000000-5b8c-4ffa-b0d9-38e86ca1f51d`) to `"optional"` unblocked `rook_gh2_reader.inspect()` and `gh2_document(action="open")` while keeping all offline suites green (`reader-py`: 466 passed / 73 skipped; `reader-cs`: 341 passed / 37 skipped; `test_gh2_project_index.py`: 13 passed).
2. **Fixture A (`phase3_topology.ghz`) Confirmed Every Topology Feature:**
   - 14 objects, 4 wires, multi-wire ordering, parameter modifiers/expressions, groups, Rhino-referenced geometry, sliders, panels, toggles, colour swatches, value lists, `Shout`/`Listen`, and both `Python 3` and `C#` scripts round-tripped cleanly across `save` -> `close` -> `open` (`preObjectCount == postObjectCount == 14`, `preWireCount == postWireCount == 4`).
3. **Fixture B (`phase3_shared_clusters.ghz`) Proved Exact Cluster Persistence & Revealed Live vs Reopen Nuance:**
   - On disk (`.ghz`), the carrier Cluster (`InnerDocument` child present) and hash-only Cluster (`InnerDocument` child omitted) share identical `InnerDocumentHash` (`d206db3c-600d-2811-aa0c-010e1d30e65f`), and every outer port stores its exact inner mediator GUID in `obj/Parameters/{in,out}/i[*]/CustomValues["__cluster"]` (`Typ=11`, `Guid128`).
   - **Important Live SDK Finding:** Live CLR `Grasshopper2.Components.Standard.Cluster` does **not** expose `InnerDocumentHash` (`NONE`), and after saving & reopening `.ghz`, GH2 gives each Cluster instance a cloned `InnerDocument` with distinct `Document.Identity` GUIDs while preserving `c1.EntangledClusters` (listing both cluster IDs) and identical inner object `InstanceId`s. Therefore, live exporters must derive shared cluster equivalence/hashes from `EntangledClusters` + canonical inner document contents rather than `InnerDocument.Identity`.
4. **Rhino 9 Bake Hash & Provenance UserString Verified:**
   - `GeometryBase.ToJSON(SerializationOptions)` SHA-256 is deterministic (`same=True`) and geometry-sensitive (`moved_diff=True`, `h1=5d306b87ca6762cd...`).
   - `Attributes.SetUserString('rook.provenance.v1', stamp)` inside an Undo record survived `Undo()` (`undone_gone=True`) and `Redo()` (`redone_match=True`).

---

## 2. Fixture A: `.ghz` NodeTable Layout (`phase3_topology.ghz`)

Source artifacts: [phase3_topology.ghz](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_topology.ghz), [phase3_topology_inspect.json](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_topology_inspect.json), [phase3_topology_tree_summary.json](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_topology_tree_summary.json).

- **Archive entries (`format_version: 2`, `32,820` bytes):** `version` (25 B), `Document.root` (node tree, 40,971 B uncompressed, 282 nodes, 1,207 items, 14 objects), `Requirements.root` (4 plugins: `Grasshopper`, `Mathematics`, `Metamathics`, `Scripting`), `canvas.png`.
- **Objects container:** `Document/Objects[-1]/blob[0..N-1]` (`No = 14`). Each `blob` has metadata items `kind`, `name`, `pId`, `pName` and child `obj`.

### Per-Entity Layout & Reopen Measurements

| Entity | Empirical `blob/obj` Structure in `.ghz` | Key Observations |
|---|---|---|
| **Component** (`Addition`, `AssignBakeColour`) | `obj`: `Threading`, `__ioid`, `id`, optional `UserName`; children: `CustomValues`, `Nomen`, `Parameters/{in,out}/i[*]`; each port has `id`, `Access`, `AccessVariability`, `ExpressionEnabled`, optional `ExpressionText`, `FallbackName`/`UserName`, `Requirement`, child `Inputs/Ids`, `Outputs/Ids`, `Modifiers`, `Nomen` | Multi-wire on `Value A` (`234cfa69-...`): `Parameters/in/i[0]/Inputs/Ids` stores `['e5881fb8-...', 'b3fb13b7-...']` (ordered `[SliderA, SliderB]`). Identical order observed pre-save and post-reopen. |
| **Wire Ordering & Representation** | Stored symmetrically in `Inputs/Ids` (`Guid128[]` of upstream source port/param `id`) and `Outputs/Ids` (`Guid128[]` of downstream target port/param `id`) | Standalone parameters expose `obj/id` directly in wires; component ports expose `obj/Parameters/{in,out}/i[*]/id`. |
| **Modifiers & Expressions** | Port item `ExpressionText` (e.g. `'x * 2'`); child `Modifiers` holds booleans only when enabled (`Flatten=True`, `Reverse=True`, `Graft=True`, `Simplify=True`) | Post-reopen snapshot confirmed `flatten`, `reverse`, `graft`, `simplify`, `expressionText: "x * 2"` preserved; note `"principal"` modifier was not reflected separately in snapshot modifiers JSON (`reverse: true` present). |
| **Enabled / Preview Flags** | Disabled `Toggle` wrote `obj/Activity = 0` (`Integer32`); preview-hidden `Curve` wrote `obj/Display = 0` (`Integer32`); enabled/visible objects omit `Activity`/`Display` | Absence means default enabled/visible (`Activity=Enabled`, `Display=Visible`). |
| **Number Slider** (`NumberSliderObject`) | `obj/UserName`, `GripDisplay`, `GripColour`; `obj/InternalNumber` (`Decimals`, `Lower`, `Upper`, `Value` as `Decimal96`); `obj/PersistentData/β[0]/ι` (`Float64[]`) | Both `[0, 1]` bounds (`Decimal96`) and current `Float64` tree data (`PersistentData`) are stored. |
| **Data Panel** (`DataPanelObject`) | `ShowColumns`, `ShowIndices`, `ShowItems`, `ShowMetas`, `ShowPaths`, `ShowTypes`, `VerticalOffset`; `obj/PersistentData/β[0]/ι` (`String[]`: `['hello', 'world']`) | Explicit UI flags and string array tree values preserved. |
| **Toggle / Swatch / Value List** | `ToggleObject`: `ToggleState` (`Boolean`); `ColourSwatchObject`: `Discrete`, `Palette`, child `Colour` (`Alpha`, `Channel[0..3]`, `Space`); `ValueListObject`: `ItemNames` (`String[]`), `ItemTexts` (`String[]`), `ListSelection` (`Boolean[]`), `Mode` | Self-contained item arrays make full parameter state extraction lossless from both live SDK and `.ghz`. |
| **Rhino Reference** (`CurveParameter`) | `obj/PersistentData/β[0]` has `ι` (`Byte` blob), `τ` (`Rhino.Geometry.LineCurve, ...`), child `μ[0]` (`n=['Rhino', 'Id']`, `t=30`, `v=Guid128` `'4a33f054-6ad0-4d72-a77e-b4a96648a1b4'`) | `inspect.documents[0].references == 1`. Meta entry `μ` key `['Rhino', 'Id']` carries exact RhinoDoc object `Guid`. |
| **Scripts** (`Python3Component`, `CSharpComponent`) | `obj` has `MarshGuids`, `MarshInputs`, `MarshOutputs`, `Threading`, `UserName` (plus `GraftStandardOutputLines`); child `obj/Script` has `Text` (**Base64** UTF-8 source), `Title`; child `Script/LanguageSpec` has `Taxon` (`'*.*.python'`, `'*.*.csharp'`) and `Version` (`'3.*'`, `'*.*'`); dynamic ports in `Parameters/{in,out}` include auto-generated `Console` (`out/i[0]`) + user params (`InVal`/`OutVal`, `InNum`/`OutStr`) | Decoding `Script/Text` (`T3V0VmFsID0gZmxvYXQoSW5WYWwpICsgMS4w` = `OutVal = float(InVal) + 1.0`) gives full script source directly from `.ghz`. |
| **Groups** (`GroupObject`) | `obj/Content` (`Guid128[]` member `InstanceId`s), `obj/GroupColour` (`'Red'`), `obj/UserName` (`'ProbeGroup'`) | Preserved identically across reopen (`memberIds` `[e5881fb8-..., b3fb13b7-...]`). |
| **Shout / Listen** (`Special.Shout`, `Special.Listen`) | Wireless mediation by `UserName` (`'Name'`); `DependencyIndex = -1` on `Listen`; empty `Inputs/Ids` and `Outputs/Ids` unless also explicitly wired | `rook_gh2_reader.inspect()` surfaces both in `declared[]` (`cluster_boundary: null` when top-level). |

---

## 3. Fixture B: Shared-`InnerDocument` Clusters (`phase3_shared_clusters.ghz`)

Source artifacts: [phase3_shared_clusters.ghz](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_shared_clusters.ghz), [phase3_shared_clusters_inspect.json](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_shared_clusters_inspect.json), [phase3_shared_clusters_tree_summary.json](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_shared_clusters_tree_summary.json).

1. **Creation & Sharing in Rhino 9 SDK:**
   - Created `C1` (`64ad6137-ff59-4b74-829c-c560dfd8def2`, `UserName="DoubleAdd"`) via `gh2_cluster(action="create")` from `{InnerNum, Addition}`.
   - Created `C2` (`357c84a8-ccb0-458d-8721-a6ae7b4f2dca`) via `c2 = Cluster(); c2.InnerDocument = c1.InnerDocument; doc.Methods.DropObject(c2, PointF(300, 240), al)`.
   - Live pre-save check: `c1.InnerDocument.Identity == c2.InnerDocument.Identity == dd6bae92-dd46-4793-a6d7-c6fca57ee910` (`SAME_ID=True`, though Pythonnet proxies had `SAME_OBJ=False`), and `c1.EntangledClusters` returned `[64ad6137-..., 357c84a8-...]`.
2. **Carrier vs Hash-Only `.ghz` Disk Representation:**
   - Archive stored `Document.root` with **1** embedded `InnerDocument` copy despite **2** Cluster instances (`inspect.work.stored`: 2 docs / 10 objects; `inspect.work.expanded`: 3 docs / 14 objects):
     - **OBJ 2 (`64ad6137-...`, Carrier):** `InnerDocumentHash = 'd206db3c-600d-2811-aa0c-010e1d30e65f'`; children `['CustomValues', 'InnerDocument', 'Nomen', 'Parameters', 'Pins']`; `inspect.objects[2].inner = {"doc": "/2", "stored": true}`.
     - **OBJ 3 (`357c84a8-...`, Hash-Only Shared Instance):** identical `InnerDocumentHash = 'd206db3c-600d-2811-aa0c-010e1d30e65f'`; children `['CustomValues', 'Nomen', 'Parameters', 'Pins']` (**no `InnerDocument` child**); `inspect.objects[3].inner = {"doc": "/2", "stored": false}`.
3. **Exact Boundary-Port Mapping (`OuterParam <-> InnerMediator`):**
   - On both `OBJ 2` and `OBJ 3`, each boundary port's `CustomValues` carries `Key="__cluster"` (`Typ=11`, `Guid128`):
     - `obj/Parameters/in/i[0]/CustomValues["__cluster"]` = `'a5fb7e55-ee12-48c1-99e8-e68c2dfba82f'` (matches inner `Grasshopper2.Parameters.Special.Listen` mediator `InstanceId` with `ClusterBoundary=1` inside serialized `/2`).
     - `obj/Parameters/out/i[0]/CustomValues["__cluster"]` = `'981e87ac-8e1f-431e-be0a-e3795659b6fb'` (matches inner `Grasshopper2.Parameters.Special.Shout` mediator `InstanceId` with `ClusterBoundary=2` inside serialized `/2`).
   - Outer port `id`s differ per instance (`b7e64107-...` / `42f4e1bd-...` on C1 vs `e637a498-...` / `13250422-...` on C2), while both instances' `CustomValues["__cluster"]` point to the exact same shared inner mediator IDs!
4. **Live Reopen Identity Split:**
   - After `save` -> `close` -> `open`, `REOPEN_C1_INNER_ID = 8610f3e9-...` and `REOPEN_C2_INNER_ID = 7c3eaba6-...` (`SAME_ID=False`), yet `REOPEN_C1_ENTANGLED` still contains BOTH `{64ad6137-..., 357c84a8-...}` and their inner object `InstanceId`s match (`e4c7594f-...`, `31d99282-...`, `d34b2030-...`, `2659808a-...`).
   - **Design Consequence:** `Cluster.InnerDocumentHash` does not exist as a CLR property in live memory (`NONE`), and `InnerDocument.Identity` diverges per instance upon `.ghz` reload. Thus, Phase 3.1/3.2 must compute canonical `gh.clusterVersionId` deterministically from canonicalized inner-document structure (or `InnerDocumentHash` in `.ghz` + normalized live topology hash across `EntangledClusters`), **never** from `InnerDocument.Identity`.

---

## 4. Rhino 9 Geometry Hashing & Provenance Stamp Undo/Redo

Observed in `phase-3-0-report.json` (`stampGeomProbe`):
- `GeometryBase.ToJSON(SerializationOptions)` SHA-256:
  - Identical `LineCurve(Point3d(0, 50, 0), Point3d(10, 50, 0))` -> `same=True` (`5d306b87ca6762cd...`).
  - Mutated `LineCurve(Point3d(0, 50, 0), Point3d(10, 51, 0))` -> `moved_diff=True`.
- `rook.provenance.v1` UserString Undo/Redo (`BeginUndoRecord` / `EndUndoRecord`):
  - `Attributes.SetUserString('rook.provenance.v1', stamp)` returned `set=True`, `got == stamp`, `Undo()` deleted the newly added object (`undone_gone=True`), and `Redo()` restored it with matching UserString (`redone_match=True`). (Note: `doc.Undo()`/`doc.Redo()` returned `False` in Pythonnet wrapper while executing cleanly; `Gh2Handlers.Bake.cs` relies on Rhino undo records / `BeginUndoRecord`, which behaved atomically.)
