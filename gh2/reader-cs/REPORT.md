# R1 — C# reader of Grasshopper 2 `.ghz` files: report

Brought up to bundle v4 (`artifacts\rhino9-gh2\step3\bundle\v4`, revision
`2df9892cfbe9c8e04fa7d460ce38d9e9b1035cf3fccd5ce03989b68a10c7ae57` as announced; I did not open `v4.sha256`).
Nothing is committed, staged or stashed.

## 1. Tests and the executable (v4)

Command: `dotnet test C:\UDEV\Rook\.claude\worktrees\gh2-reader\gh2\reader-cs\Rook.Gh2.Reader.Tests -c Release`

| Run | Passed | Failed | Skipped |
|---|---|---|---|
| `ROOK_GH2_FIXTURES` = the v4 bundle path | 2505 | 0 | 13 (the scale probe, see §3) |
| `ROOK_GH2_FIXTURES` not set | 312 | 0 | 33 (20 bundle tests and the 13 of the scale probe, each skipped by name with the reason) |
| the scale probe: `ROOK_GH2_SCALE=1`, filter `FullyQualifiedName~ScaleTests` | 14 | 0 | 0 |

With the bundle: all 1,969 `fixtures\dev` files give exactly the bytes of `expected\dev`; all 133 negatives give their
code with a cause that fits the template, and as a tree give what the README says; all 29 boundary cases give exactly
`expected.json`, and as a tree are read, or refused with their `tree_code`; all 27 vectors pass.

Executable, rebuilt in Release with 0 warnings:
`C:\UDEV\Rook\.claude\worktrees\gh2-reader\gh2\reader-cs\Rook.Gh2.Reader.Cli\bin\Release\net8.0\Rook.Gh2.Reader.Cli.exe`.
Run by hand on v4: the two `.data` negatives (`inspect` and `tree` exit 3, `node_entry_unlisted`, entry 3); the two
`reference-later-…` negatives (`inspect` exit 3, `shared_reference_unresolved`; `tree` exit 0); the four new cases to
be read (`inspect` exit 0 and bytes identical to `expected.json`; `tree` exit 0); the bundle's table with a member
name twice inside a member no reader uses (exit 2, one line on stderr, nothing on stdout).

## 2. What changed for v4

Each test was written first and seen to fail, except where the table says how else it was shown to be able to fail.

| CHANGES item | Change in the reader | Seen to fail first |
|---|---|---|
| A1 | An entry whose name ends in `.data` (ASCII case-insensitive) is refused in phase 6 like an unlisted `.root`: the first such record of either kind, in directory order. | Yes: the reader read all five names, with a node tree, with opaque bytes and empty. |
| A2 | The look-ahead for a later carrier is rewritten from the rule. **My reader was wrong on both probe differences:** it took a later `blob` with a second child for no carrier (it said `shared_reference_unresolved`), and it took an indexed `InnerDocument` for the named child (it said `shared_reference_form_unsupported`). | Yes, on exactly those, and on an indexed namesake beside the named item or child. |
| B1 | See §3: the reader was not bounded. Most of this round's change is here. | Yes: the scale probe, 7 of 11 cases; and the digest test (64 MB allocated for one text of 4 MiB). |
| B2 | None. The file's bytes are taken once into one array; the hash, the size and everything else are of that array. | Passed at once. Shown able to fail: a reader that touches the stream's position fails the new test. |
| B3 | None: a member name twice in any object, at any depth, was already refused; the four duplicates and "`typ` on a `store` field is ignored" were as written. | Passed at once. Shown able to fail: with the duplicate check switched off, 6 tests fail. |
| B4 | None. | — |

Nine deliberate breakages of the new code were each caught by a test and then undone (duplicate names; the order
of `expanded_documents` and `total_work`; a document let go while still open; a tree fault raised ahead of phases 5
and 6; a too-long tree raised ahead of a later tree fault; the two manifests judged in the wrong order; an output
held while it is counted; a manifest's array kept past its room; the stream sought).

No result or refusal for any file of the bundle differs from the v3 state of the reader except through A1 and A2.

## 3. B1: bounded — what was wrong, what changed, the peaks

### The probe

`Rook.Gh2.Reader.Tests\ScaleTests.cs` is new and stays. With `ROOK_GH2_SCALE=1` each case makes a file that is as
bad as the default limits allow, then runs the Release command line on it — `inspect` and `tree` — inside a Windows
job object whose memory limit is 268,435,456 bytes, and fails unless the run ends with exit 0 or 3, within 20 seconds
and 33,554,432 bytes of output. The peak is the job's own figure (`PeakJobMemoryUsed`; it includes about 3 MiB of the
command interpreter that starts the reader inside the job). `ROOK_GH2_SCALE_MEMORY` sets a smaller ceiling.

### What it found in the v3 reader

**Seven of eleven cases ended with exit −532462766 (out of memory), all near 200 MiB.** Two things you should know:

- **A .NET reader does not have 256 MiB under that job.** The runtime sees the job's limit and caps its managed heap
  at 75% of it: 201,326,592 bytes. A run that "peaked at 208 MB" was at its cap, not 48 MB below the ceiling.
- The v3 reader held the file, every node entry and `Plugins.txt` expanded, a table of 44 bytes a node, and one
  object per line of `Plugins.txt` and per stored document, all at once. A `Plugins.txt` of 64 MiB of 45-byte lines
  alone needed about 450 MB.

### What changed

1. **One buffer.** Every entry is expanded into one buffer as long as the largest entry. No expanded entry is kept.
2. **Work ahead of its turn, refusals in their turn.** While an entry's bytes are in the buffer the reader does
   what later phases need of it: phase 7 for a node entry (without a table), phase 9 for a manifest, and for `tree`
   the count of the output's bytes. A refusal found that way is kept and raised when its phase is reached, if
   nothing earlier refused the file. The order of refusals is that of the format description; new tests hold it
   to that for every order of the entries.
3. **`tree`** is counted in that first pass and written in a second, in which each node entry is expanded again.
   The tree form is written straight from the entry's bytes; `tree` builds no table at all.
4. **`inspect`**: each manifest's array of the result is made while the manifest is read, and given up once the
   two together are longer than `result_bytes` (the refusal for that still comes last of all). `Document.root` is
   expanded a second time, the file's bytes are let go, and only then is the document's table made.
5. **The table of nodes** is 20 bytes a node (was 44) and is made once, at its exact length.
6. **Stored documents**: once there are more than `expanded_documents` the file is bound to be refused in phase 10,
   so the reader keeps no record of documents or objects for a result that will not be made. Phase 8 goes on
   unchanged and refuses first if it has cause to.
7. **Output**: counted first, then written into an array of exactly its length, or to stdout. An output that will
   be refused for its length is now never held, also not through the entry points.
8. **Digest**: the texts go into the hash through a buffer of 4 KiB.
9. **Expanding is faster**: setting up a code table cost a loop per code; it is a table look-up now. This matters
   because some entries are now expanded twice.

### The peaks (acceptance's ceiling, this machine)

| Case | `inspect` v3 | `inspect` v4 | `tree` v3 | `tree` v4 |
|---|---|---|---|---|
| two node entries of 64 MB, arrays (file 64 MB) | 199.7 MiB | 157.1 MiB | 200.1 MiB | **138.8 MiB** |
| two node entries of 60 MiB, texts (file 63 MB) | 200.7 MiB | 151.9 MiB | 200.6 MiB | 136.6 MiB |
| document of 60 MiB of texts, file 65 MB | not run | 138.8 MiB | not run | 138.4 MiB |
| a million nodes, file 57 MB | out of memory | 129.0 MiB | out of memory | 128.6 MiB |
| 249,999 stored documents, file 55 MB | out of memory | **160.8 MiB** | out of memory | 118.6 MiB |
| 499,999 objects, file 55 MB | out of memory | 119.5 MiB | out of memory | 119.0 MiB |
| `Plugins.txt` of 64 MiB of the shortest lines | out of memory | 110.8 MiB | 84.7 MiB | 84.1 MiB |
| the same beside `Requirements.root` of 60 MiB | out of memory | 128.9 MiB | 179.5 MiB | 114.7 MiB |
| digest over 15 texts of 4 MiB, file 63 MB | 196.6 MiB | 137.4 MiB | out of memory | 136.9 MiB |
| the bundle's `digest-strings-15x4MiB` | — | 76.4 MiB | (you measured 208 MB) | 76.5 MiB |
| 60 MiB of the smallest dynamic blocks, an `other` entry | 81.9 MiB, 3.9 s | 81.8 MiB, 3.8 s | 82.0 MiB, 3.8 s | 81.2 MiB, 3.8 s |
| document of 60 MiB of one-byte dynamic blocks | 78.5 MiB, 6.5 s | 79.4 MiB, 3.9 s | 83.6 MiB, 6.7 s | 78.6 MiB, 3.8 s |
| the same, not the last entry (expanded twice) | not run | 79.0 MiB, 7.4 s | not run | 78.5 MiB, **7.5 s** |

**Worst peak: `inspect` 160.8 MiB (168,632,320 bytes), `tree` 138.8 MiB (145,489,920 bytes). Worst time 7.5 s.**
No output above 15.7 MB.

### How far inside

- Under a ceiling of 192 MiB every case still passes. Under 176 MiB `inspect` fails on the two cases with two full
  node entries. Under 160 MiB every case whose file and largest entry are both near 64 MiB fails, for both commands;
  the others (a million nodes, the documents, the objects, the `Plugins.txt` cases, the slow streams) still pass.
- That is the floor of this design: **the file's bytes and one expanded entry, 128 MiB at the limits**, plus for
  `inspect` up to 16 MiB of manifest arrays: 144 MiB at worst, against a heap cap of 192 MiB. Going below it would
  mean not holding the file in one piece.
- The worst time is two expansions of the slowest stream I could make; the faster table set-up took it from 13 s
  to 7.5 s. I do not know that no slower stream exists.

### Three things you may not expect

- **F1.** For a file of 16 MiB or more, `Inspect` asks the runtime for a full collection once, right after the
  file's bytes are no longer needed (`GC.Collect`, aggressive mode). Without it the runtime keeps the freed 64 MiB
  committed and the document's table does not fit under a tight ceiling. In a host with a large heap of its own
  that one collection costs time. It happens for large files only.
- **F2.** An out-of-memory error is still an exception: it is not turned into a refusal.
- **F3.** The scale probe is opt-in: it takes a minute and needs Windows.

## 4. Where v4 is unclear, silent or wrong

- **N1** — format description §7, later carrier: a later `blob` that has both a child `obj` and a child `obj[k]`.
  "Among its children exactly one is named `obj` and carries no index (other children … do not matter)" makes it a
  carrier; "an indexed namesake of any of the three … makes the `blob` no carrier" makes it none. I follow the
  second sentence: no carrier, `shared_reference_unresolved`. The same reading for an indexed `InnerDocumentHash`
  or `InnerDocument` beside the named one. No case holds any of the three.
- **N2** — format description §7 names four made cases as witnesses; the bundle holds two.
  `reference-later-carrier-blob-extra-child` and `reference-later-hash-indexed` are not in `negatives\`.
- **N3** — `contract\canonical-form.md` §3: "(U+0001 is written ``)" — the escape itself is missing from the
  sentence. It is `\u0001`, six bytes.
- **N4** — `contract\cli.md`, "Bounded": "nothing whose size an input controls beyond its stored bytes is held in
  memory". Taken word for word no reader with a table of nodes meets it: a node is at least 15 stored bytes and my
  table has 20 for it; an object's record is 56 bytes. I read it as: nothing is held twice, and nothing that will
  be refused or digested is held. What this reader holds is in §3.
- **N5** — `contract\cli.md`, "Bounded", is silent on what a runtime makes of the job's limit (§3: 75% for .NET).
  A peak near 200 MiB from a .NET reader is a reader at its limit.
- **Assumptions that stay mine, unchanged:** U12 (no check at a root node before its child count), U17 (a node named
  `InnerDocument` that is not a child of an `obj` stays in its document's own part), U18 (`declared` member `null`
  under a table whose kind lacks the field), U23 (`archive_bytes`, `entry_uncompressed_bytes` and `result_bytes` act
  as min(limit, 2,147,483,591)), U24 (an I/O error of the stream and a null argument are thrown).

Nothing in v4 that I believe changes a result wrongly.

## 5. What I opened outside `bundle\v4\` and `gh2\reader-cs\`

Nothing: not bundle v1, v2 or v3, not `v4.sha256`, not `gh2\reader-py\`, not `contracts\`, `support-*` or
`acceptance\`, not the shared notes folder. I ran `dotnet`, file reads inside those two folders, and
`git status` / `git diff --stat` limited to `gh2\reader-cs\`. Every file the tests make is under the test project's
own output folder.

## 6. Earlier rounds, for the record

- **v1:** the reader was written from bundle v1; its report listed 24 assumptions (U1–U24) and four bundle issues.
- **v2:** folder counts checked like array counts and counted as elements; `result_bytes`; eighteen limits; object
  index −1 for every D-3 breach; C-5, C-4, C-6 at a carrier. The case `limit-array_elements-at` contradicted the
  rule; the reader followed the rule, and v3 corrected the case.
- **v3:** stricter table loading (a keyed-bag field with `indexed` true, an empty `value_types`, an empty `typ`,
  and four duplicates cli.md did not name then and names now).
- The scale figures of the v1 report (3.6 s, 226 MiB of working set) were from two files and are replaced by §3.
- The library has no `PackageReference`. The zip container, the CRC-32 and the inflater are the reader's own code,
  because rule A-11 needs the number of compressed bytes a stream used.
