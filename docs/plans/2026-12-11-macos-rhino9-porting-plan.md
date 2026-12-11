# macOS Rhino 9 Porting Plan (Apple Silicon)

Date: 2026-12-11
Target branch: `feat/macos-rhino9`
Status: Ready for macOS execution

## 1. Scope & Hardware Target

- **Host OS & Silicon:** macOS on **Apple Silicon (M-series required)** — McNeel's Rhino 9 C/C++ SDK for Mac does not support Intel Macs.
- **Rhino Host:** **Rhino 9 for Mac** (`.NET 8` / `.NET 10` managed runtime + Rhino 9 C/C++ SDK).
- **Phase 1 (Core Port — this plan's primary target):**
  - Native C++ plugin (`RookNative`) compiled as an arm64 macOS `.rhp` bundle via CMake/Xcode against `mcneel/rhino_sdk_cpp`.
  - Managed companion (`src/Rook`) + Grasshopper 2 bridge (`src/Rook.Gh2`) supporting GH1, GH2, and companion-backed block/viewport routes.
  - Python MCP server (`mcp_server/src/rook/`) working with external MCP clients (Claude Code, Claude Desktop, Codex CLI, Cursor).
- **Phase 2 (Deferred Optional Parity):** Embedded WebUI panels (`RookChat`, `Vision`, `Knowledge`), Keychain secret storage, arm64 OCCT/ffmpeg, Cocoa AI Gumball hooks. `RookBim` (Autodesk Revit) remains permanently Windows-only.

---

## 2. Mac Prerequisites & Toolchain Setup

Follow McNeel's official guide (`https://developer.rhino3d.com/guides/cpp/installing-tools-mac/`):

1. **Rhino 9 for Mac** (Apple Silicon build).
2. **Xcode** (Mac App Store; open once to finish component setup) + Xcode Command Line Tools:
   ```bash
   xcode-select --install
   ```
3. **Homebrew, CMake, and Git:**
   ```bash
   brew install cmake git
   ```
   *(Git LFS is only needed if building Windows `.lib` targets; macOS links against `.tbd` files directly via standard Git.)*
4. **Rhino 9 C/C++ SDK:**
   - Clone or add `https://github.com/mcneel/rhino_sdk_cpp` (submodule or local checkout per McNeel's Rhino 9 Mac C++ guide).
5. **.NET SDK:** Install `.NET 8` and/or `.NET 10` SDK (matching Rhino 9 Mac's active .NET Core runtime).
6. **Python Environment:** Install `uv` + Python 3.12 for `mcp_server/`:
   ```bash
   cd mcp_server && uv venv .venv --python 3.12 && uv pip install -e ".[test]" --python .venv/bin/python
   ```

---

## 3. Canonical macOS Paths (Cross-Layer Alignment)

> **Important .NET pitfall on macOS:**
> On macOS, `.NET`'s `Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)` resolves to `~/.local/share`, whereas macOS convention (and Rhino's own app support directories) is `~/Library/Application Support`.
> Meanwhile, `src/RookNative` currently reads `LOCALAPPDATA` (falling back to `$TMPDIR/rook`), and Python `mcp_server/src/rook/bridge.py` (`resolve_discovery_folder`) checks `LOCALAPPDATA` and falls back to `tempfile.gettempdir() / "rook"`.

Pick **one** canonical macOS root and enforce it identically across all three runtimes (`RookNative` C++, `Rook` C#, and `mcp_server` Python):

- **Recommended canonical root:** `~/Library/Application Support/Rook`
  - **Discovery:** `~/Library/Application Support/Rook/discovery` (`instance-{PID}-native.json`)
  - **Data / ACP / GH2 / Logs:** `~/Library/Application Support/Rook/data` and `~/Library/Application Support/Rook/logs`
  - **Settings / Artifacts:** `~/Library/Application Support/Rook/settings.json` and `~/Library/Application Support/Rook/artifacts`
- **Legacy fallback & overrides:**
  - Keep reading legacy `$TMPDIR/rook` discovery records in `bridge.py` as fallback.
  - Honor explicit environment overrides (`ROOK_INSTALL_ROOT`, `ROOK_DATA_DIR`, `ROOK_MODE`) everywhere.
- **Files to align:**
  - `src/RookNative/RookServer.cpp` (`ResolveDiscoveryRootInfo`)
  - `src/Rook/RookPaths.cs` (`SharedDiscoveryFolder`, `SettingsRoot`, `ArtifactsRoot`)
  - `src/Rook.Gh2/Gh2PolicyGuard.cs` (GH2 root resolution when `LocalApplicationData` differs from macOS App Support)
  - `mcp_server/src/rook/bridge.py` (`resolve_discovery_folder`)
  - `mcp_server/src/rook/runtime_paths.py` (`resolve_runtime_paths`)

---

## 4. Phase 1 — Core Porting Workstreams

### Workstream A: `RookNative` (`src/RookNative/`)

Roughly ~40 of the 46 handler files are already pure Rhino C++ SDK + openNURBS + `nlohmann::json` + `cpp-httplib`. Isolate Windows-only code in the seams below without breaking Windows MSVC builds.

1. **CMake build for macOS arm64 (`src/RookNative/CMakeLists.txt`)**
   - Add `CMakeLists.txt` + macOS `Info.plist` targeting an arm64 `.rhp` loadable bundle against `mcneel/rhino_sdk_cpp`.
   - **Do NOT modify** `RookNative.vcxproj` or `RookNative.vcxproj.filters` unless explicitly needed; keep Windows MSBuild intact.
2. **Precompiled header (`src/RookNative/stdafx.h`)**
   - Guard `WIN64`, `winsock2.h` / `ws2tcpip.h`, MFC headers (`afxwin.h`, `afxext.h`, `afxcmn.h`, `afxrich.h`, `afxdisp.h`, `shlobj.h`), `RHINO_SDK_MFC`, and `rhinoSdkPlugInLinkingPragmas.h` behind `#ifdef _WIN32`.
   - Add macOS Rhino 9 SDK umbrella includes in `#elif defined(__APPLE__)`.
3. **Main-thread modal dispatch (`src/RookNative/Threading/MainThreadDispatcher.{h,cpp}`)**
   - Keep `CRhinoIsIdle` (`CIdleWatcher`) and `CRhinoEventWatcher` (`CCommandWatcher`) — both are Rhino SDK cross-platform.
   - Gate `commctrl.h`, `SetWindowSubclass`, `RemoveWindowSubclass`, `WM_ROOK_DISPATCH`, and `PeekMessage` under `#ifdef _WIN32`.
   - On `#ifdef __APPLE__`, drain queued modal-loop tasks via GCD (`dispatch_async(dispatch_get_main_queue(), ...)`) or a `CFRunLoopSource` attached to the main run loop.
4. **UTF-8 / wide-string conversions (`src/RookNative/Models/DocumentHelpers.h` & callers)**
   - Replace `MultiByteToWideChar` / `WideCharToMultiByte` in `DocumentHelpers.h`, `RookServer.cpp`, `Handlers/GrasshopperProxyHandler.cpp`, and `Handlers/IntersectionHandler.cpp` with cross-platform `ON_wString` / `ON_String` UTF-8 conversions.
   - **Watch `wchar_t` width:** `wchar_t` is 32-bit (UTF-32) on macOS vs 16-bit (UTF-16) on Windows. Avoid raw `std::wstring` ↔ UTF-8 assumptions; prefer `std::string` (UTF-8) at HTTP/JSON boundaries and `ON_wString` at Rhino SDK boundaries.
5. **Native↔Managed bridge exports (`src/RookNative/Handlers/GrasshopperProxyHandler.cpp`)**
   - Replace raw `__declspec(dllexport)` / `__stdcall` on `RookRegisterGhBridge`, `RookClearGhBridge`, `RookRegisterGh2Bridge`, `RookClearGh2Bridge`, `kRookGhBridgeAbiMarker`, and `kRookGh2BridgeAbiMarker` with cross-platform export/calling-convention macros (e.g., `__attribute__((visibility("default")))` on macOS, empty calling-convention macro on arm64).
6. **Discovery, process IDs, and companion loading (`src/RookNative/RookServer.cpp`, `src/RookNative/RookNativePlugin.cpp`)**
   - Replace `GetCurrentProcessId()` → `getpid()`, `LOCALAPPDATA` → canonical macOS discovery root, and `OutputDebugStringA` → `stderr` / Rhino log.
   - Replace Win32 `HANDLE` / `CloseHandle` companion-load thread in `RookNativePlugin.cpp` with `std::thread`.
   - Verify how Rhino 9 Mac registers and loads the companion `.rhp` (`g_RookManagedPlugInId`) when triggered from `RookNative` (pre-registered / sibling bundle vs package layout).
7. **File containment in import/export (`src/RookNative/Handlers/ImportExportHandler.cpp`, lines ~1178–1225)**
   - Gate the NT/Win32 `HANDLE` path containment block to `#ifdef _WIN32` and implement POSIX `realpath` / `open(..., O_NOFOLLOW)` containment on macOS.
8. **Phase 1 `#ifdef _WIN32` feature gates (return structured `unsupported_on_platform` or safe no-op until Phase 2):**
   - `src/RookNative/Interactive/GumballManager.cpp` (`SetWindowsHookExW` `WH_MOUSE` / `WH_KEYBOARD` hooks).
   - `src/RookNative/SceneGraph/OcctExecutor.cpp` & `OcctAdjacencyEngine.cpp` (`ntdll.dll` `RtlDllShutdownInProgress`, `CreateThread`, Windows OCCT `.lib`s).
   - WinHTTP section of `src/RookNative/Handlers/IntersectionHandler.cpp` (`WinHttpCloseHandle`, `GetModuleFileNameW`).
   - Retired `/director/*` Win32 helpers (`src/RookNative/Handlers/DirectorFrame.cpp` `GetEnvironmentVariableW`, etc.).

---

### Workstream B: Managed Companion (`src/Rook/` & `src/Rook.Gh2/`)

1. **`src/Rook.Gh2/Rook.Gh2.csproj`**
   - Switch `<TargetFramework>` from `net8.0-windows` to `net8.0` (or conditional `net10.0` if targeting Rhino 9's default runtime).
   - Add macOS Rhino 9 `.app` `HintPath` resolution (`.../Rhinoceros.app/Contents/Frameworks/RhCore.framework/Versions/A/Resources/...` or exact Rhino 9 Mac `.app` layout verified on-machine) for `RhinoCommon.dll`, `Rhino.UI.dll`, `Eto.dll`, `Grasshopper2.dll`, and `GrasshopperIO.dll`.
   - Verify `Gh2PolicyGuard.cs` canonical path/symlink checks on macOS (`CreateFileW`/`GetFinalPathNameByHandleW` are already guarded with `OperatingSystem.IsWindows()`).
   - Note: `gh2/reader-cs`, `gh2/support-cs`, and `gh2/graphroots-cs` already target plain `net8.0` with zero Windows dependencies.
2. **`src/Rook/Rook.csproj`**
   - Guard Windows-only constants/packages/references (`ROOK_WEBVIEW2`, `Microsoft.Web.WebView2`, `System.Drawing.Common`, `System.Security.Cryptography.ProtectedData`, `RookBim.dll`, `RookCad.dll`) to Windows builds.
   - Add macOS Rhino 9 `.app` reference `HintPath`s so `Rook.rhp` builds on macOS with GH1, GH2, and companion-backed block/viewport routes active.
3. **Cross-platform native export resolution (`src/Rook/InternalBridge/NativeGhBridgeRegistrar.cs` & `NativeGh2BridgeLoader.cs`)**
   - Replace `[DllImport("kernel32.dll")] GetProcAddress` and Windows `ProcessModule` (`RookNative.rhp`) assumptions with `System.Runtime.InteropServices.NativeLibrary.TryLoad` / `NativeLibrary.TryGetExport`.
   - Resolve the loaded macOS `RookNative` binary path inside `RookNative.rhp/Contents/MacOS/...` (or loaded `ProcessModule` matching `RookNative`).
4. **Align paths & remove `System.Drawing.Common` from core routes**
   - Update `src/Rook/RookPaths.cs` to use `~/Library/Application Support/Rook` on macOS.
   - Replace any `System.Drawing.Common` bitmap usage in active capture/GH handlers (e.g., `src/Rook/Handlers/ViewportHandler.cs`) with `Eto.Drawing` / RhinoCommon `ViewCapture` APIs so `.NET 8+` on macOS does not throw `PlatformNotSupportedException`.

---

### Workstream C: Python MCP Server (`mcp_server/src/rook/`)

1. **`mcp_server/src/rook/bridge.py`**
   - Fix `_is_pid_alive(pid)` (currently unconditionally calls `ctypes.windll.kernel32.OpenProcess`, raising `AttributeError` on macOS) by adding a POSIX branch using `os.kill(pid, 0)` (treating `ProcessLookupError` as dead and `PermissionError` as alive).
   - Align `resolve_discovery_folder()` with `~/Library/Application Support/Rook/discovery` on `sys.platform == "darwin"`, keeping `$TMPDIR/rook` as fallback.
2. **`mcp_server/src/rook/runtime_paths.py`**
   - Verify macOS `data_root`, `logs_root`, and `runtime_root` fallbacks work cleanly without `LOCALAPPDATA`.
3. **`install.sh`**
   - Update the macOS setup path so it generates `.mcp.json` / `~/.claude.json` / `~/.codex/config.toml` cleanly for `mcp_server` without relying on the obsolete pre-`RookNative` `net48/Rook.rhp` copy step.

---

## 5. Phase 1 Acceptance & Verification Checklist

- [ ] **Native C++ build:** CMake/Xcode produces arm64 `RookNative.rhp` bundle with zero Clang errors.
- [ ] **Native load & discovery:** Opening Rhino 9 for Mac loads `RookNative.rhp` without crash/dialog and writes `~/Library/Application Support/Rook/discovery/instance-{PID}-native.json`.
- [ ] **Companion & GH bridges:** `Rook.rhp` and `Rook.Gh2.dll` load in Rhino 9 Mac; `GET /capabilities` reports native + GH1 + GH2 ready.
- [ ] **Python unit tests:** `pytest` unit suite passes inside `mcp_server/.venv` on macOS (verifying `_is_pid_alive`, `resolve_discovery_folder`, and `runtime_paths`).
- [ ] **Live MCP smoke test:** External Claude Code / MCP client connects via `rook-mcp` and passes:
  - `ping`
  - Basic Rhino geometry create & query
  - GH1 slider-to-panel test
  - `gh2_status` / `gh2_read` / `gh2_edit`
- [ ] **Windows regression check:** Pull `feat/macos-rhino9` back to Windows and confirm `RookNative.vcxproj` (MSVC `14.44.35207`), `Rook.csproj`, and `Rook.Gh2.csproj` still build and pass existing tests.

---

## 6. Phase 2 Backlog (Deferred Optional Parity)

- **Embedded WebUI panels (`RookChat`, `Vision`, `Knowledge`):** Implement macOS WebView host (`WKWebView` / Eto `WebView`), build/bundle arm64 `prime-agent`, and add a POSIX process-group launcher replacing `mcp_server/src/rook/agent/chat/win32_job_launcher.py`.
- **Secret storage:** macOS Keychain secret store replacing Windows DPAPI (`ProtectedData` in `DpapiGenerationSecretStore.cs` and `VisionSecretStore.cs`).
- **Vision / Video / Imaging:** macOS arm64 `ffmpeg`, `Eto.Drawing` / cross-platform decoder replacing `WicWebpValidator.cs` & `System.Drawing.Common`, POSIX resource limits replacing `WindowsFramingJobNative.cs`.
- **OCCT adjacency:** Link Homebrew arm64 `opencascade` for `OcctExecutor` / `OcctAdjacencyEngine`.
- **AI Gumball:** Cocoa `NSEvent` local monitor / Rhino callbacks replacing `SetWindowsHookExW` in `GumballManager.cpp`.
- **Out of scope permanently:** `RookBim` (Autodesk Revit is Windows-only).

---

## 7. First Session Kickoff Order on the Mac

1. `git fetch origin && git checkout feat/macos-rhino9`
2. Verify Rhino 9 for Mac (`arm64`), Xcode + CLI tools, CMake, `.NET 8`/`.NET 10` SDK, and `mcneel/rhino_sdk_cpp`.
3. Create `src/RookNative/CMakeLists.txt` + `Info.plist` and fix compile errors across `stdafx.h`, `MainThreadDispatcher`, `DocumentHelpers.h`, `GrasshopperProxyHandler.cpp`, `RookServer.cpp`, `RookNativePlugin.cpp`, and `ImportExportHandler.cpp`.
4. Update `Rook.Gh2.csproj`, `Rook.csproj`, `NativeGhBridgeRegistrar.cs`, `NativeGh2BridgeLoader.cs`, and `RookPaths.cs`, then build and verify bundle loading inside Rhino 9 Mac.
5. Patch `_is_pid_alive` + discovery/data paths in `bridge.py` / `runtime_paths.py`, set up `mcp_server/.venv`, and run the Phase 1 acceptance checklist.
