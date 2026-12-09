# RookCAD Verification & RiA 1.3.13 Baseline Capture

This folder holds diagnostic and live-verification scripts for **RookCAD** on **AutoCAD 2025 + Rhino.Inside.AutoCAD 1.3.13**.

## Slice 0: Capture Baseline on Unmodified Host (`collect_ria_baseline.ps1`)

`collect_ria_baseline.ps1` is strictly **read-only** (it never edits the registry, AutoCAD, Rhino, or Rook files). It correlates a single `acad.exe` PID across:
- Running `acad` / `Rhino` processes and loaded Rook / Rhino / AutoCAD modules
- Installed `.bundle` manifests (`C:\ProgramData\Autodesk\ApplicationPlugins` and `%APPDATA%\Autodesk\ApplicationPlugins`)
- Rhino 8 HKCU plugin keys (`RookNative` and `Rook` companion) and any `Scheme*` subkeys
- `%LOCALAPPDATA%\Rook\discovery` (and legacy `%TEMP%\rook`) discovery JSONs, `companion-*.json`, `companion-load-{PID}.log`, and `companion-startup.log`
- Live HTTP probes (with `X-Rook-Client` header): `GET /ping`, `GET /capabilities`, `GET /gh/status`, `POST /viewport` (legacy `{}` and `{"captureBackend":"tier3"}`)
- Sanitized MCP client profile settings (`ROOK_MCP_TOOL_PROFILE`, `ROOK_MODE` — no keys or secrets)

### How to run (3-phase capture in one AutoCAD session)

Run from PowerShell in one continuous AutoCAD 2025 + Rhino.Inside.AutoCAD session:

```powershell
$out = "$env:TEMP\ria-baseline"

# 1. Start AutoCAD 2025 + start Rhino.Inside.AutoCAD (keep Rhino window hidden)
.\docs\rook_docs\rookcad-verify\collect_ria_baseline.ps1 -Phase hidden -OutDir $out

# 2. Show the Rhino window inside RiA
.\docs\rook_docs\rookcad-verify\collect_ria_baseline.ps1 -Phase rhino_shown -OutDir $out

# 3. Open Grasshopper inside RiA
.\docs\rook_docs\rookcad-verify\collect_ria_baseline.ps1 -Phase gh_open -OutDir $out
```

Share the generated archive (`%TEMP%\ria-baseline.zip`) so we can inspect the exact failing stage (native companion load vs. Rhino scheme registration vs. managed StartupGate vs. MCP profile) before implementing Slice 1's startup changes.
