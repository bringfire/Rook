# The branch `campaign/rhino9-gh2-workspace`

This branch exists to carry the Rhino 9 / Grasshopper 2 campaign's working papers from one of the owner's machines
to another. It is `main` plus one or more commits that add files `main` deliberately ignores.

**Never merge it and never open a pull request from it.** The reader code is on `feat/gh2-reader`, not here.

## What is on it

- The eight campaign plans and designs under `docs\superpowers\specs\` and `docs\superpowers\plans\`
  (every file whose name contains `rhino9-gh2`).
- From `artifacts\rhino9-gh2\`: `README.md`, `claims-ledger.md`, this file; each step's `progress.md` (the ledger);
  each step's `report\` folder; `step2\RUN-SHEET.md`; `step2\tools\`.

- `artifacts\rhino9-gh2\notes\`: copies, taken on the date of the commit, of the assistant's notes that bear on the
  campaign. `notes\memory\` holds 13 memory files (the campaign's running state, and the owner's standing
  instructions on review, branches, merging, pushing, builds and tooling). `notes\hand-over-note.md` is the note
  kept for sessions working on the campaign. They are copies: the originals live under the desktop user's profile
  and go on changing there.

Start reading at `artifacts\rhino9-gh2\notes\memory\rhino9-gh2-campaign.md` (its last paragraphs are the newest
state), then `artifacts\rhino9-gh2\claims-ledger.md`, then the newest step's `progress.md`.

To make the notes standing memory on another machine, copy the files of `notes\memory\` into that machine's memory
folder for this project (`%USERPROFILE%\.claude\projects\C--UDEV-Rook\memory\` when the checkout is at
`C:\UDEV\Rook`) and add one index line per file to the `MEMORY.md` there. Do not replace that machine's
`MEMORY.md`. A file of the same name already there is that machine's own note: compare before overwriting.

## What is not on it (still only on the desktop, user `bring`)

- Result files over 1 MB in the report folders, 14 files, 91.5 MB: every `step3\report\acceptance*.json` except
  the two `-hand` files and `acceptance-reserve.json`; `step1a\report\census.9.1.26315.13001.json`;
  `step1a\report\examined-types-table.v0.json`. The written reports that cite them are here.
- Everything else under `artifacts\rhino9-gh2\`, about 2.9 GB: the probes and their output, the API graph, the
  research reports, the reviewer's rounds, the fixtures, the test corpora and every evidence folder, and
  Step 2's payload (the 93 plug-in files of Rook 1.8.0), inventory and evidence.
- The assistant's other memory notes (31 files about other work), and the notes folder on the desktop itself:
  `notes\` exists only on this branch, so on the desktop it appears only after the restore command below.

A statement in a ledger or report that points to one of those files cannot be checked on another machine until
the file is brought over.

## Putting the files in place on another machine

From the main checkout (`C:\UDEV\Rook`), on any branch. The files land at the same paths as on the desktop and stay
ignored there, so `git status` does not show them. Files of the same name already there are overwritten.

```powershell
git fetch origin
```

```powershell
git restore --source origin/campaign/rhino9-gh2-workspace --worktree -- artifacts/rhino9-gh2 'docs/superpowers/*/*rhino9-gh2*'
```

## What does not travel at all

Step 2's measurements are about the desktop: its test account `rook-testing-user`, its Rhino 8 and Rhino 9 installs
and the package staged there for Rhino 9. `step2\tools\` refuses to run under any other user name, and
`build_payload.py` needs the desktop's installer log. The ledgers and tools write paths as `C:\UDEV\Rook\…`.

## Updating it

The branch is written from the desktop's main checkout without switching branches: the files are added to a
temporary index (`git add -f` with `GIT_INDEX_FILE` set) on top of the branch's own tip and committed with
`git commit-tree`. JSON files over 1 MB are left out by rule.
