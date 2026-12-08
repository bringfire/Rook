# Examined-types table — the account behind each row

GH2 build 9.1.26315.13001. Table: `gh2\contracts\examined-types-table.json` (worktree `feat/gh2-reader`).
Built by `step3\tools\table_v1.py` from oracle dumps of files GH2 wrote. Nothing here comes from step 1a's `table_v0` or
from the API graph. The sections below the next one were written for revision 1 and still hold, except where revision 2
says otherwise.

## Revision 2 (2026-11-23): what changed, and why

Revision 1 was built from development and held-out families and checked at acceptance against a reserve its author had
not opened. The reserve showed **four files that GH2 wrote and revision 1 refused** — 4 of 220, 2 of the 64 shipped
examples in it. Each is now a witness:

| Reserve file | What revision 1 lacked | Revision 2 |
|---|---|---|
| the census file of `Cluster` (a default instance) | it has no `CreatedBy` / `CreatedAt` keys | those keys are optional, not always |
| the census file of Data To File (a default instance) | it has no `FilePath` key | optional |
| shipped `IsovistDirection.ghz`, object 8 | `ModifiedBy` (and `ModifiedAt`) on an examined type where no file had shown them | rule E-1 below |
| shipped `LoopRepeatPin.ghz`, object 2 | `LoopAccess` in a cluster input's keyed bag (and `LoopCycle` in an output's) | listed, optional, with this witness |

The census files of **all six** types had fallen in the reserve (they are one family, `census:Grasshopper2`), so
revision 1 never saw a default instance of any of them. Revision 2 is built from every set.

**Rule E-1 — the editor's stamp keys (decided by the owner, 2026-11-23).** `CreatedBy`, `CreatedAt`, `ModifiedBy` and
`ModifiedAt` are allowed, optional, at `obj/CustomValues` — and nowhere else — of **every** examined type, whether or
not a file shows them on that type, with the `Typ` and value types files show for them (`CreatedBy`, `ModifiedBy`:
`Typ` 10, String; `CreatedAt`, `ModifiedAt`: `Typ` 12, DateTime64). This is the one place where a row allows a field
at a path no witness of that type shows. Reason: GH2's editor stamps any object it creates or changes; without the rule
a file touched in the editor is refused for a string and a date that have no effect. Where they are witnessed:
`CreatedBy`/`CreatedAt` on Listen, Shout and Cluster; `ModifiedBy`/`ModifiedAt` on Cluster and on Listen (`IsovistDirection.ghz`,
object 8). In the table each such entry on a type without its own witness says so in its
`witness` ("rule E-1 (not shown on this type; …)"), and the table's `rules` member states the rule. A reader needs no
special case: the keys are simply listed.

**What revision 2 does not have:** an unseen set. Every file GH2 wrote that this campaign holds is now in the build.
The check of revision 2 is that all 3,921 corpus files are inside their rows except the 24 that carry a left-out
subtree (`table-check.json`: 2,908 instances) — a check the table was built to pass. The first files that can test it
are the ones the owner saves by hand in the GH2 editor (plan Task 15).

**Still left out:** `PersistentData`, `HardMetaData`, `SoftMetaData` — unchanged from revision 1; the owner's direction
is to probe what GH2 does with the stored type name and close `PersistentData` before step 4a ships.

Evidence classes used below: **PAIR** = a four-save variation pair (one setting changed alone; `fixtures\pairs\<build>\var-*`,
its `made.json` and `pair.json`); **FIXTURE** = a generated fixture with its record; **SHIPPED** = a McNeel example read in
place; **LIVE** = a step 1a probe record (claim number in `claims-ledger.md`).

## What a row is, and what it is not

- A row lists, for one type, every stored item and keyed-bag key **at the exact path where a witness shows it**, its value
  type(s), and whether it is present in every occurrence of its parent node (`always`) or only in some (`optional`).
  Child nodes are `one` (exactly one per parent), `optional` (none or one) or `indexed` (a run counted by a sibling item).
- Presence and child counts are judged **per parent node**, not per object (a cluster with no inputs does not make an
  input's `Access` optional).
- A row constrains names, paths and value types. **It does not constrain values.** That is why two subtrees are left out
  (below): what makes them risky is a value, and a table of this shape cannot bound it.
- The keyed bag's own `Count`, `Key[i]`, `Typ[i]`, `Val[i]` items are rules of the format description. So are inner
  documents: a cluster's `InnerDocument` child is traversed by the format's rules whether or not `Cluster` has a row.

## Left out of revision 1 (witnessed, not allowed)

| Subtree | Where witnessed | Why it is not allowed |
|---|---|---|
| `PersistentData` | Listen, Shout, a Data To File input, a cluster input (PAIR `var-*-PersistentData-*-s`, 8 pairs) | It stores an assembly-qualified .NET type name (item `τ`, e.g. `System.Int32, System.Private.CoreLib, Version=10.0.0.0, …`) for the tree and again for each twig, then values of that type. What GH2 does with the name when it reads was not observed. A table of path, name and value type would pass any name. |
| `HardMetaData`, `SoftMetaData` | Listen only (PAIR `var-listen-object-*MetaData-*-s`, 4 pairs) | Typed name-value pairs (`n[i]`, type code `t[i]`, value `v[i]`). Witnessed for a string (code 40) and an integer (code 2) only; GH2's interface offers at least seventeen value kinds. |

**Cost, stated plainly:** a file in which one of the six types carries typed-in data on a parameter, or metadata, is refused
with `examined_field_unexpected` naming the path. None of the 167 shipped examples outside the reserve does. The 24 files
of those 12 pairs are in the corpus as files that must be refused. Closing `PersistentData` needs (a) an observation of what
GH2 does with `τ` on reading and (b) value constraints in the table — a step 4a matter, listed for the owner (call CP-8).

## The check (Task 3 Step 3)

`table_v1.py` checks every instance of the six types outside the reserve against the kept rows: **2,870 instances; 24 files
have a field outside their row, all 24 inside a left-out subtree; 0 other violations** (`report\table-check.json`).
The check can fail: it failed on the first build (rows built from development families only missed `CreatedBy`,
`CreatedAt`, `ModifiedBy`, `ModifiedAt`, `SortKey` and an absent `UserName`, all shown by held-out shipped files), which is
why rows are built from development and held-out families together and the reserve is the unseen check at acceptance.

## Settings varied alone

`p08_variation` lists by reflection every settable property of each type, of each of its parameters and of its attributes
object, and varies each alone: every enumeration value; for text an empty, an ASCII and a non-ASCII value (`variations`,
332 pairs). The settings of non-simple type that this cannot reach were listed (`other-settings`) and varied by hand
(`special`, 123 pairs): all thirteen modifiers on every parameter-like target, the colour override (RGB on every target;
CMYK, HSL and a half-transparent RGB on Listen), both metadata bags, persistent data, the image sampler's size and both
domains. Not varied, with the reason: `PostProcessInputTrees` (a delegate, not storable), `Document` and `ParentObject`
(ownership), `Pivot` (differs across fixtures already), `InnerDocument` (FIXTURE `cluster*`, `bindings`),
`Listen.DependencyA..D` (FIXTURE `listen-*`, the path-form and combination fixtures), `DataFromFile.SetFile`
(FIXTURE `dff-source-*`, `dff-slot-*-active-*`), `SetTargetFile` (an editor prompt; the stored `FilePath` is varied).

Result per type (`report\table-account.json` has every setting with the items it moved):

| Type | Pairs | Settings | Took, nothing stored | Did not take |
|---|---|---|---|---|
| Listen | 54 | 38 | — | — |
| Shout | 77 | 32 | — | — |
| Data To File | 69 | 45 | `ShowTentativeInputs`, `ShowTentativeOutputs` (attributes) | — |
| Data From File | 86 | 40 | the same two | — |
| Image sampler | 66 | 36 | — | one of three `ImageUri` values (the empty text) |
| Cluster | 103 | 68 | — | `ShowTentativeInputs`, `ShowTentativeOutputs` |

Between unchanged saves only the 25-byte `version` entry differs in every one of these pairs.

## Shared by all six (points 1 to 3)

- `blob | kind, name, pId, pName` — the object's description and its plug-in's id and name; `kind` restates the user name
  and, for a Listen, its provider (`parameter: "p1.ghz→Spacing"`), so it changes with them (PAIR `UserName`,
  `DependencyIndex`, `ClusterInput`).
- `obj | __ioid` (the type), `obj | id` (PAIR `InstanceId`), `obj | UserName` — **absent when the name is empty** (PAIR `UserName-0`).
- `obj | Activity, Display, Relevance, Selection, DisplayStyle` — **absent at their default**, present once changed (PAIR each).
- `obj/Nomen` (one): `Name, Info, Chapter, Section, Rank, Slot` — the type's names; `Info` changes with a Listen's or Shout's role.
- `obj/CustomValues` (one): `Attr.Pivot`, `Attr.Bounds` (position and box), and the type's own keys below.
- Parameters — the object itself for Listen, Shout and the image sampler; `Parameters/in|out/i[*]` for the components:
  `Access, AccessVariability, Requirement, ExpressionEnabled` always; `ExpressionText, FallbackName` when set (PAIR);
  `Inputs | Ids`, `Outputs | Ids` (wires; PAIR `wire-added`); `Modifiers` (one) holding one Boolean per modifier that is on
  and `Trim` when not zero (PAIR, thirteen each); `ColourOverride` (optional) with `Space, Channel[i], Alpha`.
  `AccessVariability` moves `Access` with it for one of its values (PAIR `AccessVariability-0`).
- Components (`Data To File`, `Data From File`, `Cluster`): `obj | Threading` always, `IconMode` when changed;
  `Parameters | MetaMixingBehaviour` and `Parameters/in | n`, `Parameters/out | n` (the counts).

## Listen (effect class 2)

1. Own fields: `DependencyIndex` (always; −1 = none, 0 to 3), `Dependency[0..3]` (path type; filled slots only),
   `ClusterBoundary` (optional). Witnesses: FIXTURE `listen-abs`, `listen-active-file[a-d]`, `listen-slot-a`, `listen-up3`,
   `listen-down3`, `listen-file-clusterinput`, `listen-file-clusterindex`, `bindings`; PAIR `DependencyIndex-0..3`,
   `ClusterInput-0`, `ClusterIndex-0`. (The reserve holds `listen-rel`, `listen-both`, `listen-both-differ` and
   `listen-slot-b/c/d`; they are not cited and were not used.)
2. Children: `CustomValues, Inputs, Modifiers, Nomen, Outputs` one each; `ColourOverride` optional.
3. Conditional: `ClusterInput` → `ClusterBoundary` 1; `ClusterIndex` → 3; neither → the item is absent. Each also rewrites
   `Nomen | Info` and `blob | kind`. A slot can be filled and not active; the active slot can be empty (combination fixtures).
4. Effects (LIVE): reads the provider file of the active slot when the consumer is solved, and runs the provider's scripts
   (F6); an open consumer re-solves when an existing provider is overwritten (F7); not on open (F8); names match by
   wildcard and id (F10); a relative-only path does not resolve inside a cluster or a pathless document (F9).
5. Reading: reopening and saving again changes no item of `listen-active-filea` or `listen-active-fileb`. In
   `listen-abs` (a path assigned in absolute form only) it **rewrites `Nomen | Info`**: the text ended in the absolute
   provider path and afterwards ends in `.\p1.ghz`. So `Nomen | Info` and `blob | kind` restate the provider as display
   text, a second stored copy of a location that GH2 itself rewrites. The table lists both under `locations` as display
   text, not an authority; the stored path value did not change (`step3\resave\listen-abs\treediff.txt`).

## Shout (effect class 2)

1. Own keys: `StreamData` (Boolean), `StreamPath` (string), `StreamBackup` (Boolean); `ClusterBoundary` (optional item).
   Witnesses: FIXTURE `shout-plain`, `shout-stream`; PAIR `StreamData`, `StreamPath` (5), `StreamBackup`,
   `ClusterOutput` (2), the same again from a streaming base (`var-shout-stream-*`).
2. Children as Listen.
3. Conditional: each stream key is **absent until set away from its default** (the pair adds a key and raises `Count`);
   `StreamBackup` is true by default, so its key appears when it is turned off. `ClusterOutput` → `ClusterBoundary`.
4. Effects (LIVE, F13): with streaming on, writes `StreamPath` on every solve; with backup on, the earlier content is put
   under `GH2 Data Backup\` beside the target on the first solve of a new session, and follows a junction there; a held
   target is skipped without a message. The backup place is derived, not stored.
5. Reading: nothing changes (`resave\shout-plain`, `shout-stream`).

## Data To File (effect class 2)

1. Own keys: `FilePath` (string, always), `Overwrite` (Boolean, always). FIXTURE `dtf-target`, and `dtf-solved.ghz` in
   the `dff-loaded` fixture; PAIR `FilePath` (3), `Overwrite`.
2. Children: `Parameters/in/i[*]` indexed (one witnessed), each with `CustomValues, Inputs, Modifiers, Nomen, Outputs`;
   `Parameters/out` holds only `n`. No output parameter was ever seen.
3. Conditional: none found.
4. Effects (LIVE, F14): writes `FilePath` when solved; the `GrasshopperPlugin` assembly appeared in the process during
   that document's life.
5. Reading: nothing changes (`resave\dtf-target`). The file saved after a solve (`dtf-solved.ghz`) stays inside the row.

## Data From File (effect class 2)

1. Own keys: `SlotA, SlotB, SlotC` (strings), `ActiveSlot`, `AutoUpdate`. FIXTURE `dff-source-a`, eight of the nine
   `dff-slot-*-active-*` fixtures (slot with active slot; the ninth and `dff-source-b/c` are in the reserve),
   `dff-loaded`; PAIR `ActiveSlot` (2), `AutoUpdate`.
2. Children: **`Parameters/out/i[*]` exists only once the component has read a file.** Every earlier witness named a
   source that did not exist and stored no output at all; `p08_variation.dff-loaded` wrote a data file with Data To File,
   read it, and the component then stored one output parameter. Its settings were varied from that base
   (`var-dff-loaded-*`, 63 pairs). An output parameter stores no `CustomValues` child (unlike an input of the other types).
3. Conditional: a slot key is present only when that slot is set; `ActiveSlot` and `AutoUpdate` only when changed.
4. Effects (LIVE, F14 and `dff-loaded`): reads the file of the active slot when solved; the number of outputs follows the
   file's content.
5. Reading: nothing changes (`resave\dff-source-a`, `dff-slot-c-active-a`, `dff-loaded`).

## Image sampler (effect class 2)

1. Own keys: `ImageUri` (string), `Output`, `FilterType`, `FilterRadius`, `BoundaryX`, `BoundaryY`,
   `DomainX0, DomainX1, DomainY0, DomainY1` (Float64), `Attr.Size` (always). FIXTURE `image-file`;
   PAIR `Output` (9), `FilterType` (4), `FilterRadius`, `BoundaryX/Y` (3 each), `ImageUri` (3), `DomainX`, `DomainY`, `Size`.
2. Children as Listen.
3. Conditional: every own key except `Attr.Size` is absent until set; a domain is two keys that appear together.
4. Effects (LIVE, F14, `p08_locations.image-address`): reads `ImageUri`; a stored `http://127.0.0.1` address was requested once.
5. Reading: nothing changes (`resave\image-file`).

## Cluster (effect class 1)

1. Own: `InnerDocumentHash` (always), keys `CreatedBy, CreatedAt` (always), `ModifiedBy, ModifiedAt` (five families;
   first witness SHIPPED `ColourFromHsp.ghz`), `LoopSolution`, `RelayMessages` (when changed). Each parameter's bag holds
   `__cluster` (a GUID). FIXTURE `cluster`, `cluster-nested`, `cluster-shared`, `cluster-listen-file`, `cluster-boundary`,
   `bindings`; PAIR `LoopSolution`, `RelayMessages`.
2. Children: `Parameters/in/i[*]` (0 to 2 witnessed), `Parameters/out/i[*]` (1 witnessed), each with five children and
   an optional `ColourOverride`; `Pins` (one, never with content); `InnerDocument` (traversed, not a row matter).
   An input's `Nomen` has `SortKey` always; an output's sometimes.
3. Conditional: a cluster that shares another's inner document stores the hash and no `InnerDocument` (FIXTURE
   `cluster-shared`, `bindings`). Which is which is a rule of the format description.
4. Effects: none of its own; what its inner document's objects do. n clusters on one stored document open as n live
   documents (F16) — the reason the limits count expanded work.
5. Reading: **reopening and saving adds `ProjectionPoint` and `ProjectionZoom` to each stored inner document**
   (`resave\cluster`, `cluster-shared`, `cluster-listen-file`, `bindings`); the cluster's own fields and
   `InnerDocumentHash` do not change. So the hash is not taken over those items; what it is taken over is not known.

## What the table does not decide (Task 3 Step 4)

Nesting, shared references and the traversal of inner documents are rules of the format description. A cluster whose type
were not in the table would be reported as unexamined and its inner document would still appear in `documents`, `objects`
and `work`.

## Thin witnesses, named

Fields shown by exactly one family, that is by one pair made for that purpose (`report\table-candidate.json`, `families`):

- on every target: `Activity`, `Relevance`, `Selection` (and `Display` on most);
- in each `Modifiers` node: eight of the thirteen flags (`Flatten, Graft, Increment, Randomise, RemoveEmptyTwigs,
  RemoveInvalidItems, RemoveMetaData, Renumber`); the other five also appear in the "several" pair;
- `ColourOverride` on every target except Listen (one RGB pair each; Listen has four);
- `LoopSolution`, `RelayMessages` (cluster); `FilterRadius`, the four domain keys (image sampler).

Each is a deliberate one-setting witness, and none was seen in a file made in the editor. The owner's hand-saved files
(Task 15) are the first editor-made check of these rows.

## Revision 3 (2026-11-24): the keyed bags of parameters

Built by `tools\table_v3.py` from the frozen revision 2 (bundle v4's copy) and corpus v3. Fourteen additions, nothing
else. Account of the evidence: `report\hand-batch-2.md` section 1, `report\editor-saved-2.md` sections 4 and 6,
`report\layout-bag-survey.json`.

| Position | Added | Witness |
|---|---|---|
| Data From File, `obj/Parameters/out/i[*]/CustomValues` | the bag itself, optional; `Attr.Bounds`, optional | `hand:h5-files.ghz`, `hand:h8-stream-image.ghz` (253 interface-made outputs have no bag) |
| Cluster, `…/in/i[*]/CustomValues` and `…/out/i[*]/CustomValues` | `Attr.Pivot`, optional | `hand:h9-cluster-siblings.ghz` (the pasted copy's parameters) |
| Data To File input, Data From File output | `Attr.Pivot`, optional | rule E-2; shown on 2 hand and 196 shipped parameters, not at these positions |
| all four positions | `ModifiedBy`, `ModifiedAt`, optional | rule E-2; shown on 859 parameters of other types in 231 shipped files; on no parameter of an examined type; on no file of build 9.1 made here (three renamed parameters carry no stamp) |

**Rule E-2** is in the table's `rules`. It is the author's, written after the owner asked that the parameter bags be
settled in one revision; rule E-1 (the owner's, 2026-11-23) allows the same four stamp keys by rule on object bags.
What E-2 does not allow, and why: `__hiddenWires` (31 shipped parameters), `DefaultOutput` (12) and every other key —
what they do is not known, so an examined type's parameter carrying one is still refused.

The Typ and value type of each added key are read from the corpus, not typed in: `Attr.Bounds` 106 / four Float32;
`Attr.Pivot` 102 / two Float32; `ModifiedBy` 10 / String; `ModifiedAt` 12 / DateTime64. The tool stops if a key shows
a second pair.

**The check.** Under revision 3 and description revision 4 every one of the eleven hand-saved files is read, and the
24 files with a left-out subtree are the only files refused for a field (as before). No unseen set remains for the
table: every hand file was used to build it.

**Rule E-2, 2026-11-24, later:** the owner was asked whether to keep the two stamp keys that no 9.1 file shows on a
parameter and answered "Keep them". The rule stands as written in revision 3.
