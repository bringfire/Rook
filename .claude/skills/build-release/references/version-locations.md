# Version Locations

Every release requires 14 edits across these 10 files. Replace the old version with
the new semantic version (`X.Y.Z`) in every location.

## 1. `mcp_server/pyproject.toml` — 1 edit

```toml
version = "OLD"  # -> "NEW"
```

## 2. `mcp_server/uv.lock` — 1 local-project edit

Do not edit the lock manually. After changing `pyproject.toml`, run `uv lock` and
require the resulting diff to change only the local `rook-mcp` project version. Stop
if a third-party package, version, source, or hash changes.

## 3. `installer/RookSetup.iss` — 1 edit

```text
#define MyAppVersion "OLD"  ->  #define MyAppVersion "NEW"
```

## 4. `src/Rook/Rook.csproj` — 1 edit

```xml
<Version>OLD</Version>  <!-- -> NEW -->
```

> Note: `src/RookCad/RookCad.csproj`, `src/Rook.Gh2/Rook.Gh2.csproj`, `gh2/reader-cs/Rook.Gh2.Reader/Rook.Gh2.Reader.csproj`, `gh2/support-cs/Rook.Gh2.Support/Rook.Gh2.Support.csproj`, `gh2/graphroots-cs/Rook.Gh2.GraphRoots/Rook.Gh2.GraphRoots.csproj`, and `src/Rook.GhMedia/Rook.GhMedia.csproj` automatically inherit `<Version>$(RookVersion)</Version>` from `src/Rook/Rook.csproj`, so the release version bump remains 10 files / 14 edits.

## 5. `src/RookBim/RookBim.csproj` — 1 edit

```xml
<Version>OLD</Version>  <!-- -> NEW -->
```

## 6. `src/RookNative/RookNative.rc` — 4 edits

For version `A.B.C`:

```text
FILEVERSION A,B,C,0
PRODUCTVERSION A,B,C,0
VALUE "FileVersion", "A.B.C.0"
VALUE "ProductVersion", "A.B.C.0"
```

## 7. `src/RookNative/RookNativePlugin.cpp` — 1 edit

```cpp
: m_plugin_version(L"OLD")  // -> NEW
```

## 8. `src/RookNative/RookServer.cpp` — 1 edit

```cpp
kRookNativePluginVersion = "OLD";  // -> NEW
```

## 9. `.claude-plugin/plugin.json` — 1 edit

```json
"version": "NEW"
```

## 10. `.claude-plugin/marketplace.json` — 2 edits

Update both `metadata.version` and `plugins[0].version` to `NEW`.

## Verification

Run `uv lock` after the source version change, inspect its bounded diff, and then run:

```powershell
$newVersion = 'NEW_VERSION'
$versionPaths = @(
  'mcp_server/pyproject.toml',
  'mcp_server/uv.lock',
  'installer/RookSetup.iss',
  'src/Rook/Rook.csproj',
  'src/RookBim/RookBim.csproj',
  'src/RookNative/RookNative.rc',
  'src/RookNative/RookNativePlugin.cpp',
  'src/RookNative/RookServer.cpp',
  '.claude-plugin/plugin.json',
  '.claude-plugin/marketplace.json'
)

Select-String -Path $versionPaths -Pattern ([regex]::Escape($newVersion))
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/tests/release-surface-hygiene.tests.ps1 -Area Metadata
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/validate-claude-plugin.ps1
```

`scripts/validate-claude-plugin.ps1` runs `claude plugin validate --strict .` and accepts
only the root `CLAUDE.md` warning; see the pre-flight notes in the skill.

Expect 12 dotted-version matches: one in each ordinary version surface, two resource
string values, and two marketplace values. Verify the two comma-delimited resource
version lines separately. Finally scan these same ten files for the old version; it
must not remain.
