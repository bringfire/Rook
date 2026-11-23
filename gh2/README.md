# gh2 — reading Grasshopper 2 files (not wired in, not shipped)

This folder holds Rook's own bounded readers of Grasshopper 2 `.ghz` files and the contract they share.

**Nothing here is part of a Rook release.** The Python wheel packages `mcp_server/src/rook` only, the installer
copies that folder only, and `Rook.sln` does not include these projects. Wiring a reader into Rook's runtime is
a later step and a separate decision, and so is publishing anything in this folder.

| Path | What it is |
|---|---|
| `contracts/` | The inspection result, its canonical form, the refusal codes and their order, the limits, the examined-types table, the command-line contract |
| `reader-cs/` | R1: a .NET 8 library with no package or Rhino reference, a small console host, and its tests |
| `reader-py/` | R2: a Python package using the standard library only, and its tests |
| `support-cs/`, `support-py/` | Trusted-root containment and provider prediction. No format knowledge |
| `acceptance/` | Tests that run both readers against each other and against expected results |

The readers read a file's bytes and report what it declares. They do not run anything, and their result is
never a permission to open or solve a file.

Tests that need local fixture files read `ROOK_GH2_FIXTURES`. Without it those tests are skipped by name with
the reason; the tests that need no fixture still run.

Design: `docs/superpowers/specs/2026-11-22-rhino9-gh2-foundation-design.md` (sections 5.2 to 5.5).
