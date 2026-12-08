---
name: desktop-tooling-gotchas
description: "Tool quirks on the desktop machine (bring) learned 2026-09-19 — long Bash heredocs fail, browser-pane screenshots time out on deck-stage pages, use Playwright renders instead"
metadata: 
  node_type: memory
  type: project
  originSessionId: 9bc3bb2b-c62d-41a3-928e-acc3931c1cb2
  modified: 2026-11-22T02:10:24.826Z
---

**Registry reads from this app's shells can be stale (found 2026-11-21).** Shells started by the Claude desktop app run inside its MSIX package, with a private copy of parts of HKCU. After the user ran the Rook 1.8.0 installer, `HKCU\...\Uninstall` read from my shell still said "Rook version 1.7.0" (last written 2026-10-19), while Windows' Installed apps showed 1.8.0. **How to apply:** don't judge an install by HKCU from this shell; check files on disk, the Inno setup log in `%TEMP%`, or ask the user what Windows shows. An installer I launch from this shell would write its registry entries into the private copy, so the user should run installers themselves.

Quirks of this machine's Claude Code tooling, learned while building the Barcelona talk deck ([[barcelona-talk-coordinating-intelligence]]).

- **Long Bash heredocs fail** with "unexpected EOF while looking for matching `''`" even when quoted (`<<'EOF'`). Anything over ~60 lines: write the script or file with the Write tool, then run it. Short heredocs are fine.
- **Python prints of non-cp1252 characters crash** under Bash (`UnicodeEncodeError`). Prefix with `PYTHONIOENCODING=utf-8`.
- **Browser-pane screenshots time out** ("did not finish rendering in 5s") on heavy pages and on anything using `deck-stage.js`; viewport emulation also misreports scale there. DOM measurement via `javascript_tool` still works. For slides, render PNGs with `docs/talks/slides/render_slides.py` (Playwright, venv `docs/talks/.venv`) and Read the PNG.
- **`du -sh` with globs over paths containing spaces** prints only the first entry; loop with `for f in *; do du -sh "$f"; done`.
- **Pop-out session windows have no browser pane.** Dock the session to the main window, or open `http://127.0.0.1:<port>` in any browser.

**Why:** each of these cost several retries. **How to apply:** reach for the workaround first instead of retrying the failing tool.
