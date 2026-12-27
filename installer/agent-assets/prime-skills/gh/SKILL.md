---
name: gh
description: Build and check a new Grasshopper definition from a short text program. Use for every request to create a definition from native components, and to change one this skill built in this conversation.
---

# Grasshopper from a text program

`gh` is already installed in the Python REPL. It has three commands:

```python
import gh
print(await gh.ports("Series", "Divide Curve", "Loft"))   # exact inputs and outputs, many at once
print(await gh.build("""..."""))                           # build the whole definition, solve it, report
print(await gh.check("ribs", set={"count": 24}))           # look closer, or try a control value
```

## When not to use it

- To change a definition `gh` did not build in this conversation, such as the user's own, use Rook's `gh_snapshot` and `gh_edit`. `gh.build` never touches it: it puts new work below what is already on the canvas.
- For script or Chirp components, clusters and saved files, use Rook's own tools.
- `gh` only knows what it built in this Python session and in the document that is open. After a restart, or in a saved copy, it builds a second copy below and leaves the first alone. Do not delete the first one unless the user tells you to.
- If the user has wired something to your build, `gh.build` refuses to replace it. Change it with `gh_edit`, ask the user, or build beside it with `beside=True`. `gh.check(set=...)` also refuses to try a control that feeds a component of the user's.
- What the user changed inside your build (a slider they moved, a wire they added) belongs to them. `gh.build` refuses a program that would undo it and lists it: take it over into the program under the same variable names. That works only for parts with a variable name of their own, so give every control one. What a finished build took over is part of the program from then on. This covers wires and their order, slider, toggle and panel values, values set in an input, what an input's menu does to its data (flatten, graft, reverse, simplify, expression, degrees, invert, unitize, reparameterize), and disabled components. It does not cover deleted components (they come back), position, names, groups, preview, or any other setting in a component's menu: ask the user before you rebuild if they changed those. `gh.build` never removes a build with such a change in it. If the program cannot take a change over, or the user does not want it any more, `gh.build(program, beside=True)` builds the new version below and leaves the previous one alone. Tell the user that both are there; the older one is theirs to delete.
- A readonly conversation refuses it.

## Way of working

1. Decide the stages of the definition: controls, layout, geometry, result.
2. Call `gh.ports(...)` ONCE with every component you plan to use. You do not need to search first: write the names you know, and a wrong name comes back with the closest real ones.
3. Write the program and call `gh.build(...)`.
4. `gh.build` solves the definition and reads the result itself, so its report is the evidence; it needs no readiness receipt or `gh_snapshot` afterwards. Read the report: counts, sizes, boxes, closed or open. Compare them with numbers you work out yourself from the request. "0 errors" only means it ran.
5. Fix the program and build again. Each `gh.build` replaces the whole previous build, so always pass the complete program. If it says NOT BUILT, it did not touch the previous build. A program that gives errors does not replace a build without errors; the report shows the errors to fix.
6. Try each control with `gh.check(set={...})` and confirm the right thing changes and nothing breaks.
7. Stop when the numbers match the request. Say what you built, its controls and your assumptions.

## The program

One `name = Component(...)` per line, and every name only once. Component names are Grasshopper's own names without spaces.

```python
print(await gh.build("""
count = Slider(8, 3, 30)             # value, min, max: whole numbers give a whole-number slider
radius = Slider(6.0, 1.0, 20.0)      # decimals give a decimal slider
height = Slider(3.0, 0.5, 10.0)
i = Series(0, 1, count)              # inputs in order ...
angle = i / count * 2 * pi
base = ConstructPoint(X=radius * Cosine(angle), Y=radius * Sine(angle), Z=0)   # ... or by name
top = Move(base, UnitZ(height)).G    # .G picks an output; without it the first output is used
posts = Line(base, top)
"""))
```

- `+ - * / ** % > >= < <= ==` become components. `(x, y, z)` becomes a point. `x[0]` becomes List Item. `sin cos tan sqrt abs min max` work, and so do plain number expressions such as `2 * pi / 3`.
- A list of plain values such as `[0, 2.5, 4]` can go into any input. `Toggle(True)` is an on/off control.
- There are no loops, functions or conditions. A component runs once for every item it is given, so feed it a list.
- An input you leave out keeps Grasshopper's own default.
- Every number the user should be able to change must be a `Slider`, and everything that depends on it must be computed from it.

## Lists and branches

- Two lists into one component are matched item by item; the shorter one repeats its last item.
- An input marked LIST takes a whole branch at once: `Loft` or `PolyLine` makes ONE result per branch. For several results, put each group in its own branch.
- `GraftTree(x)` puts every item in its own branch. Feeding a grafted list and a plain list together gives every combination, one branch per grafted item.
- `CrossReference(a, b)` gives every combination in two matched flat lists, `.A` and `.B`. `a` changes fastest: with 3 and 2 items, `.A` is 0 1 2 0 1 2 and `.B` is 0 0 0 1 1 1.
- `FlattenTree(x)` puts everything in one list. `FlipMatrix(x)` swaps rows and columns. `PartitionList(x, n)` cuts a list into branches of n.
- The report shows branches, for example "40 point in 8 branches of 5". Check that it is what the next component needs.

Angles are in radians; `Radians(x)` converts degrees.
