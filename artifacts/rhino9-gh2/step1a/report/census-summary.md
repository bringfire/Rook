# Step 1a — the type census and what admission requirement A-3 would refuse (Task 7, 2026-11-23)

Scope: Rhino 9.1.26315.13001, the 15 GH2 plug-ins of P-0 (1,561 types, all shipped in the Rhino 9 install and
signed by McNeel), the 231 example definitions McNeel ships. Data: `census.9.1.26315.13001.json`,
`usage-ranking.json`, `static-storage.9.1.26315.13001.json`, the census files under
`fixtures\census\9.1.26315.13001\` (one default instance per type, **never solved**) and their oracle dumps.

## Read this first: what the census cannot see

Applied to the ten types whose file behaviour is already known (design F-6), a **default instance shows a
location in none of them** — 0 of 10. `Listen`, `Shout`, "Data To File", "Data From File", the image sampler
and the five path-as-input components all look, freshly created, like objects with nothing to declare.
Worse: "Data From File", "Text From File" and "Text To File" have exactly the same stored shape as an
ordinary component and fall into the largest shape family below. **So a type's stored shape in a default
instance says nothing about whether it declares or uses a location.** Everything in this note is an estimate
of how much work A-3 implies, not a finding that any type is safe.

## What was done

- **Census.** All 1,561 catalogue types were created (one raw add each, no solve) and saved. None failed,
  none raised a window, none hung (watchdog log: no new window, deadline not hit). The oracle read all 1,561.
- **Storage routes in a type's own code** [STATIC, API graph — what the code can do; an absence is a lead,
  not proof]: 61 types declare their own storing method; 68 use the keyed bag every object carries (their own
  code, a nested type or their attributes type); 17 call file, network or process functions; 1,438 show none
  of these.
- **Usage.** The 231 shipped definitions hold 1,952 objects (69 inside clusters) of **411 distinct types**; a
  definition uses between 2 and 22 types, median 7. 1,150 catalogue types appear in no shipped definition.

## The groups (each type counted once, in the first that fits)

| Group | Meaning | Types | Of these, used in shipped definitions |
|---|---|---|---|
| N3 | a path-typed or path-like item in a default instance | 0 | 0 |
| N4 | could not be created, saved or read | 0 | 0 |
| N2 | some storage or file code of its own by any route, or a stored shape no other type shares | 174 | 76 |
| N1 | none of that found, and a stored shape shared with other types | 1,387 | 335 |

"Stored shape" = the named items and child nodes of the object itself in a default instance, leaving out its
parameters (which are objects of their own types), with the keyed bag represented by its keys. Types with the
same storing method and the same shape form a family: **125 families, 117 of them a single type**; the
largest holds 1,323 types (ordinary components), then 59 and 49.

## The owner's question: how much would A-3 refuse, and how few examinations change that?

A definition is refused if any one of its McNeel types is not in the examined-types table. Script components
are admitted under the location rule and do not count against a definition here.

| Examined | Shipped definitions refused (of 231) |
|---|---|
| The table as it stands (the ten known types) | 231 — all of them |
| Type by type, most widely used first: 10 / 25 / 50 / 100 / 200 / 300 types | 229 / 228 / 223 / 202 / 140 / 89 |
| Type by type in order of use, to reach half / a tenth / none refused | 251 / 386 / **411 types** |
| Type by type, taking the cheapest definitions first, to reach half / a tenth | about 164 / 347 (not a proven minimum either) |
| Every N1 type treated as examined, nothing else | 231 — no change at all |
| N1 treated as examined, then N2 types one by one: 5 / 10 / 20 / 30 / 50 | 188 / 152 / 105 / 73 / 24 |
| N1 treated as examined, FURTHER types to reach half / a tenth / none refused (`Listen`, `Shout` and the other known types already counted as examined) | 18 / 51 / **74 types** |

What these numbers say:

1. **A-3 as written is not workable type by type.** Use is a long tail: after the hundred most widely used
   types are examined, 87% of the shipped definitions are still refused, because nearly every definition
   contains a few rarely used components. All 411 used types would be needed to open them all.
2. **Treating plain components as examined does nothing by itself.** Every shipped definition also contains
   at least one object with storage of its own — a scribble (in 217 of 231), a slider (162), a panel, a
   group, a picker. Those special objects are the first things that must be examined in any scheme.
3. **The two together are small — as a sensitivity estimate.** If the 1,387 N1 types could be covered by one argument, **74 further
   individual examinations** (beyond the ten known types) would clear this type-coverage calculation for every shipped definition, 18 for half. The first of them, in order:
   scribble, slider, panel, group, preset picker, protractor, point and line parameters, value list, text
   input, colour swatch, gradient editor, expression component, relay, chain.

## What the "one argument" for N1 would have to show — and has not

A caution on the words: the family grouping uses the storing method's declaring type and the set of item names and types seen in a default instance; it leaves out the parameters, how many times an item occurs, and empty child nodes. The screen behind "none found" looks for selected direct calls and naming conventions. Both are ways of sizing the work, not findings about behaviour.

N1 means only: no storage or file code was **found** in the type's own code, its nested types or its
attributes type, and its default instance stores what other types store. To treat such a type as examined
because its base class is, one would have to show, for the base class and every route:

- the same writer **and** the same reader (the reading constructor is declared by each type; "Data From
  File"'s renames stored keys as it reads);
- the same child serialisers — a component stores its parameters and pins as children, and a subtype can
  have different children;
- no use of the keyed bag by the type, its attributes type or a helper, on reading as well as writing;
- no file, network or process effect in any configuration the type supports.

1a shows none of this for any type. The search behind "none found" is over the code of the type, types
nested in it and a sibling named `<Type>Attributes`; it does not follow calls into helpers.

## One live check of the keyed-bag route

Not yet run (it needs the file trace to show that nothing opened the path). Planned as written in the plan's
Task 7 Step 11, with its stated limit: one key on one instance.

## New leads for the examined-types inventory (SC-3) [STATIC]

Types whose own code calls file, network or process functions and that are **not** in the design's F-6
inventory: `DisplayComponents.Analysis.EmapShader`, `DisplayComponents.Scene.Figurine`,
`DisplayComponents.Scene.Vehicle`, `VectorComponents.Graphs.RoadGraph` (file functions);
`MathsComponents.NumberTheory.OEISLookup` (`System.Net.WebClient` — a network request);
`TextComponents.Analysis.EncryptText` (stream reader and writer); `Grasshopper2.Components.Descriptive.AiComponent`
(`System.Diagnostics.Process`). Each is a lead to examine before step 4a ships, not a finding of what it does.

## The answer in one paragraph

With the table as the design writes it, the type-coverage part of A-3 alone would refuse every one of the 231
shipped definitions, and all 411 used types would have to be examined to clear them all. If one sound
argument could be made for the types in which this step's screen found no storage route — 1a does not
provide it, and shows that stored shape alone cannot be it — then 74 further examinations, on top of the ten
known types, would clear that calculation for all 231, and 18 for half. That is how much work the rule
implies; it is not a statement that any definition would then be admitted, or that any N1 type is safe. What one
examination costs is to be taken from Part A (the known types), which is still in progress.
