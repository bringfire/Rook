---
name: companion-release-build-deploys
description: "`dotnet build src/Rook -c Release` DEPLOYS into the installed Rhino plug-in folder (DeployToRhino target); never use it as a compile check"
metadata:
  node_type: memory
  type: feedback
  originSessionId: 501f2e3b-c00d-439b-8e03-b043bec91a83
  modified: 2026-11-21T00:54:34.694Z
---

`dotnet build src/Rook -c Release` is not a compile check. `src/Rook/Rook.csproj` has a `DeployToRhino` target (AfterTargets=Build, Release only) that copies `Rook.rhp`, `.pdb`, `.deps.json`, `.runtimeconfig.json` and dependency dlls for every target framework into `%APPDATA%\McNeel\Rhinoceros\8.0\Plug-ins\RookNative\<tfm>\` — the INSTALLED plug-in.

**What happened (2026-11-19, my mistake, PR bringfire/Rook#634 session):** I ran it from a worktree to check a C# change compiled, under a standing rule not to deploy the installed Rook. It overwrote the installed `net48` and `net7.0` companion files. `net8.0` (the one Rhino 8 loads on this machine) survived only because a running Rhino had it locked. The build "failed" with MSB3021/MSB3027 copy errors, which is how I noticed.

Restored the same day with the owner's go-ahead by copying the six files back from the main checkout build; verified byte-identical across net48, net7.0 and net8.0.

**Repeated 2026-11-20 by another route (my mistake again):** `dotnet build src/RookBim/RookBim.csproj -c Release` builds `Rook.csproj` as a project reference (net48), and that also runs `DeployToRhino`. It overwrote the installed `net48\Rook.rhp` and `Rook.pdb` with a fal-branch build, with no error because Rhino was closed. Found two hours later in the build log ("Deployed Rook.rhp to ..."); restored from the main checkout build, hashes verified. ANY Release build that references `Rook.csproj` (RookBim, Rook.Tests, the qualifiers) deploys unless `-p:RhinoPluginDir=` is passed (empty value works; `verify-vision-merge.ps1` does this).

**Why:** the installed plug-in is what the owner's Rhino and every Workbench load; replacing it from an unreviewed branch is a deploy.

**How to apply:**
- To compile-check the companion, disable the deploy: `dotnet build src/Rook -c Release -p:RhinoPluginDir=C:\__no_deploy__` (the target is conditioned on that folder existing), or build `-c Debug`. Confirm afterwards that no file under the installed folder has a new timestamp.
- Read a project's post-build targets before the first build of it in a session. `build_native.ps1` (C++ plug-in) does not deploy; I checked that one only by its output.
- The installed companion files were deployed from the main checkout's `C:\UDEV\Rook\src\Rook\bin\Release\<tfm>\` build (same sha256 as installed, 2026-10-18 22:36 build): that is where originals can be restored from, as long as nobody has rebuilt the main checkout since.

Related: [[setup-notes]], [[rhino-gh-operational-gotchas]].
