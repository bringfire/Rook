# R1 — C# reader of Grasshopper 2 `.ghz` files: report

Brought up to bundle v3 (`artifacts\rhino9-gh2\step3\bundle\v3`, revision
`445ceb4da28b20562ad480644657c84d3eaca76c10611f780cbd3ccf2c776b95` as announced; I did not open `v3.sha256`).
Nothing is committed, staged or stashed.

## 1. Tests and the executable (v3)

Command: `dotnet test C:\UDEV\Rook\.claude\worktrees\gh2-reader\gh2\reader-cs\Rook.Gh2.Reader.Tests -c Release`

| Run | Passed | Failed | Skipped |
|---|---|---|---|
| `ROOK_GH2_FIXTURES` = the v3 bundle path | 2444 | 0 | 0 |
| `ROOK_GH2_FIXTURES` not set | 270 | 0 | 16 (the bundle tests, each skipped by name with the reason) |

With the bundle: all 1,969 `fixtures\dev` files give exactly the bytes of `expected\dev`; all 128 negatives give their
code with a cause that fits the template, and as a tree give what the README says (the same refusal for phases 1 to 7,
the tree form for phases 8 to 10 unless `result_bytes` refuses it); all 25 boundary cases give exactly `expected.json`,
and as a tree are read, or refused with their `tree_code`; all 27 vectors pass. No case is excepted any more: the test
that recorded v2's contradiction is an ordinary case test again.

Executable, rebuilt in Release with 0 warnings:
`C:\UDEV\Rook\.claude\worktrees\gh2-reader\gh2\reader-cs\Rook.Gh2.Reader.Cli\bin\Release\net8.0\Rook.Gh2.Reader.Cli.exe`.
Run by hand on v3: `limit-array_elements-at` (`inspect` exit 0 and bytes identical; `tree` exit 0), `bindings.ghz`
(exit 0, identical), `limit-array_elements-over`, `zip64-locator` and `plugins-not-utf8` (exit 3, the expected code;
the last one as a tree exit 0), and a limits file given as the table (exit 2, one line on stderr, nothing on stdout).

## 2. What changed for v3

| CHANGES item | Change |
|---|---|
| A1, A2 | None in the reader: it followed the rule. The tests no longer carry an exception for `limit-array_elements-at`; a small test pins that the two `array_elements` cases turn on a folder count of 10. |
| B3 | None in the reader. The tests name `zip64-locator`, `zip-multiple-disks` and `inner-document-on-unexamined-object` again. |
| C1, C2, D1, D3, D4, D5 | None: wording, or already so. |
| D2 | Table loading now also refuses a keyed-bag field with `indexed` true, an empty `value_types`, and an empty `typ` of a keyed-bag field. The tests for these were written first and failed on exactly those three points; a member name twice in one object and the `[*]` rule already held and now have tests. |
| (not in CHANGES) | Table loading also refuses what cli.md does not name, see N1 below. Tests first, seen failing. |

Nothing else in the library changed; no result or refusal for a `.ghz` file differs from the v2 state of the reader.

## 3. Where v3 is unclear or silent

- **N1** — `contract\cli.md`, table file: the list of what makes a table not valid names "a type, child path or field
  listed twice" but not (a) a value type listed twice in one `value_types`, (b) a `typ` value listed twice in one field,
  (c) a path listed twice in `traversed_children`, (d) a path that is both a child and a traversed child. Assumed not
  valid, all four. The bundle's table has none of them.
- **N2** — `contract\cli.md`: a `typ` member on a `store` field is not mentioned. Assumed ignored, as a member a reader
  does not use (also when it is empty).
- **Assumptions that stay mine (CHANGES §E), unchanged:** U12 (no check at a root node before its child count), U17
  (a node named `InnerDocument` that is not a child of an `obj` stays in its document's own part), U18 (`declared`
  member `null` under a table whose kind lacks the field), U23 (`archive_bytes`, `entry_uncompressed_bytes` and
  `result_bytes` act as min(limit, 2,147,483,591)), U24 (an I/O error of the stream and a null argument are thrown),
  and the later carrier's `obj` read as a child without an index. On "how much of an over-long output may be held":
  this reader holds at most `result_bytes` of it through the entry points, and nothing through the command line.

## 4. What I believe is wrong in v3

Nothing that changes a result. One remark: `contract\canonical-form.md` still says "Revision 2" although its §4 and
§6 text changed in v3; `CHANGES.md` says the revision of `limits.json` stays `"2"` on purpose, and says nothing of
this file's.

## 5. What I opened outside `bundle\v3\` and `gh2\reader-cs\`

Nothing: not bundle v1 or v2, not `v3.sha256`, not `gh2\reader-py\`, not the shared notes folder. This round I ran
only `dotnet` and file reads inside those two folders.

## 6. Earlier rounds, for the record

- **v1:** the reader was written from bundle v1; its report listed 24 assumptions (U1–U24) and four bundle issues.
  Measured then on files I generated at the default limits: worst time 3.6 s (60 MiB of 12-byte dynamic deflate
  blocks), worst peak 226 MiB of working set (a 60 MiB archive with two 64 MiB node entries).
- **v2:** folder counts checked like array counts and counted as elements (C1); `result_bytes` enforced while the
  output is written (C2); eighteen limits (C3); object index −1 for every D-3 breach (A1); C-5, C-4, C-6 at a carrier
  (A6). The case `limit-array_elements-at` contradicted rule C1; the reader followed the rule, and v3 corrected the case.
- The library has no `PackageReference`. The zip container, the CRC-32 and the inflater are the reader's own code,
  because rule A-11 needs the number of compressed bytes a stream used.
