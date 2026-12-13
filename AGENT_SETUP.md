# Agent Setup Guide

> **This file is for AI agents** (Claude Code, Codex CLI, Cursor, Windsurf, or any
> MCP-compatible client). If you are an AI agent helping a user set up Rook, follow
> these instructions exactly. If you are a human, see [QUICK_START.md](QUICK_START.md).

---

## Supported AI Clients

Rook works with any **MCP-capable** assistant. Two clients get the full guided
experience:

- **[Claude Code](https://code.claude.com/docs/en/overview)** (CLI,
  [Desktop app](https://code.claude.com/docs/en/desktop), or
  [VS Code extension](https://code.claude.com/docs/en/vs-code)) — recommended for the
  complete experience: the full default MCP catalog plus the Rook **skills + session hook**, installed
  from the marketplace plugin (`/plugin marketplace add bringfire/rook-release` →
  `/plugin install rook@rook`). All three variants share the same engine and support
  hooks, plugins, skills, and MCP servers.
- **Codex CLI** — first-class: the lean MCP catalog plus progressive discovery through
  `rook_tools_search`, `rook_tools_read`, and `rook_tools_call`, together with a curated
  set of Rook skills installed by the Rook installer (to `~/.codex/skills`) and
  `AGENTS.md` guidance.

Other MCP-compatible clients (Cursor, Windsurf, and the older "Claude Desktop" chat
app at claude.ai/download) get the tools admitted by their configured profile, but not the orchestration
skills (`/design-grasshopper`, `/plan-grasshopper`, `/execute-grasshopper`, etc.)
— those are Claude Code (marketplace plugin) and Codex (installer) features. Every
client receives the Rook MCP server's instructions, which carry the Chirp and
Grasshopper routing rules. For the guided workflows, use Claude Code or
Codex.

The routed Grasshopper workflow has three user skills. Use
`/execute-grasshopper` directly for a clear, bounded build; use
`/design-grasshopper` for an ambiguous or open-ended brief; and use the optional
`/plan-grasshopper` stage when large, destructive, cross-session, or high-risk work
benefits from a durable review artifact. Design and planning are read-only;
execution owns mutation and verification.

## What Is Rook

Rook is an MCP server that gives AI agents direct control over Rhino 3D and
Grasshopper. It exposes a lifecycle-admitted, profile-filtered catalog for geometry creation, parametric modeling,
scene analysis, and more. The agent communicates with Rook via the Model Context
Protocol (stdio). Rook communicates with Rhino via HTTP on localhost.

## Prerequisites

Before starting, verify the user has:

| Requirement | How to Check | Required |
|-------------|-------------|----------|
| **Rhino 8 or Rhino 9** (Windows) | Check the installed Rhino versions and confirm the target host | For modeling |
| **Compatible MCP client** | Confirm the client can register a stdio MCP server | Yes |

> **Don't have a CLI agent installed yet?** Use its official native installer (Windows):
>
> - **Claude Code** — PowerShell: `irm https://claude.ai/install.ps1 | iex` (or `winget install Anthropic.ClaudeCode`) · [quickstart](https://code.claude.com/docs/en/quickstart)
> - **Codex CLI** — PowerShell: `powershell -ExecutionPolicy ByPass -c "irm https://chatgpt.com/codex/install.ps1 | iex"` (or `npm install -g @openai/codex`) · [repo](https://github.com/openai/codex)

## Developer Machine Convention

For source-tree development, use `main` as the shared source of truth and use task
branches only for isolated work. Do not maintain separate laptop and desktop source
branches.

Before a local deploy from source:

1. Pull current `main`.

   ```powershell
   git switch main
   git pull --ff-only origin main
   ```
2. Run:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\rook-dev-doctor.ps1
   ```

3. Close Rhino and any `python -m rook` process. To inspect or stop only Rook
   MCP Python processes, run:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\rook-mcp-processes.ps1
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\rook-mcp-processes.ps1 -Stop
   ```

4. Deploy with the repo Python runtime:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\deploy-local-testing.ps1 -UseRepoVenv
   ```

5. Restart Rhino and open Grasshopper.
6. Optionally run the developer-open live smoke flow:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\deploy-local-testing.ps1 -PayloadOnly -AllowRunning -UseRepoVenv -LiveSmoke
   ```

Prepared dev machines must set `OCCT_ROOT` to the active OCCT build root. Native
builds no longer use a hardcoded OCCT fallback path; pass `/p:OcctRoot=...` only
when intentionally overriding the shell environment for one build.

To prove a second dev machine is ready, run the same sequence from a fresh shell
on current `main` and record:

- `rook-dev-doctor.ps1` summary and the `OCCT root source` line.
- Whether `rook-mcp-processes.ps1 -Stop` stopped stale MCP processes.
- `deploy-local-testing.ps1 -UseRepoVenv` result.
- The developer-open live smoke result after Rhino and Grasshopper are open.

## Installation

1. Download the latest `Rook-Setup-<version>.exe` from:
   `https://github.com/bringfire/rook-release/releases`

2. Run the installer. It handles everything automatically:
   - Deploys Rhino plugins to `%APPDATA%\McNeel\Rhinoceros\8.0\Plug-ins\RookNative\`
   - Creates a managed Python venv at `%LOCALAPPDATA%\Rook\venv`
   - Installs the locked MCP server wheels into that venv from the bundled wheelhouse
   - Writes MCP configuration for Claude Code, Claude Desktop, and Codex CLI
   - Copies knowledge stores and Codex skills
   - Installs and promotes the manifest-verified Prime runtime used by RookChat

   No separate Prime, Node, Bun, `uv`, or system Python installation is required.

3. After install, the user must **restart Rhino**.

## MCP Configuration

After installation, the MCP server must be registered with the AI client. The
installer does this automatically. For manual setup or verification:

### Claude Code (`~/.claude.json`)

```json
{
  "mcpServers": {
    "rook": {
      "type": "stdio",
      "command": "<path-to-python>",
      "args": ["-m", "rook"],
      "cwd": "<path-to-mcp_server-directory>",
      "env": {
        "PYTHONPATH": "",
        "PYTHONHOME": "",
        "ROOK_INSTALL_ROOT": "<install-root>",
        "ROOK_DATA_DIR": "<data-directory>",
        "ROOK_MODE": "release"
      }
    }
  }
}
```

Fill in the placeholders for your install:
- `<path-to-python>`: `%LOCALAPPDATA%\Rook\venv\Scripts\python.exe`
- `<path-to-mcp_server-directory>`: `%LOCALAPPDATA%\Rook\app\mcp_server`
- `<install-root>`: `%LOCALAPPDATA%\Rook\app`
- `<data-directory>`: `%LOCALAPPDATA%\Rook\data`
- `ROOK_MODE`: `release`

**The `env` block is required.** Without `ROOK_INSTALL_ROOT` and `ROOK_DATA_DIR`,
the server falls back to repo-root detection which fails for release installs.
`doctor.py` validates these keys on startup.

### Claude Desktop (`%APPDATA%\Claude\claude_desktop_config.json`)

Same structure as above, nested under `"mcpServers"`.

### Codex CLI (`~/.codex/config.toml`)

```toml
[mcp_servers.rook]
command = "<path-to-python>"
args = ["-m", "rook"]
cwd = "<path-to-mcp_server-directory>"

[mcp_servers.rook.env]
PYTHONPATH = ""
PYTHONHOME = ""
ROOK_INSTALL_ROOT = "<install-root>"
ROOK_DATA_DIR = "<data-directory>"
ROOK_MODE = "release"
```

## Verification

After setup, verify the full stack is working:

### Step 1: Check MCP Server

In the AI client, run:
```
/mcp
```
Look for `rook` in the list. The admitted tool catalog depends on the configured client profile.

### Step 2: Ping Rhino

Ask: "Ping Rhino" or call `rhino_ping`. Expected response: `"pong"`.

If this fails:
- Rhino 8 or Rhino 9 must be running with the RookNative plugin loaded
- Run `ShowRookChat` in the Rhino command line to verify the plugin is loaded
- The plugin binds to an OS-assigned port and writes a discovery file to `%TEMP%\rook\`
- The MCP server reads this discovery file to find the port

### Step 3: Test Geometry

Ask: "Create a red sphere at the origin with radius 5"

This exercises: MCP → Python server → HTTP bridge → C++ plugin → Rhino.

## Architecture (for agents)

```
AI Client (you)
    |
    | stdio (MCP protocol)
    v
Python MCP Server (rook-mcp)     lifecycle-admitted, profile-filtered tools
    |
    | HTTP localhost (OS-assigned port, discovered via %TEMP%/rook/)
    v
C++ Plugin (RookNative.rhp)      sole HTTP server inside Rhino
    |
    | P/Invoke callbacks
    v
C# Companion (Rook.rhp)          Grasshopper bridge + chat panel
    |
    v
Rhino 3D / Grasshopper

Embedded RookChat panel (C#)
    |
    | HTTP/NDJSON
    v
Python chat service              durable association, ACP ownership, bounded projection
    |
    | ACP stdio
    v
Bundled Prime runtime            reasoning, transcript, goals, model context
    |
    | service-owned MCP declaration named `rook`
    v
Python MCP Server (rook-mcp)
```

Key points:
- The C++ plugin is the **only** HTTP server. Port is OS-assigned (not configurable).
- The Python MCP server discovers the port by reading JSON files in `%TEMP%/rook/`.
- All geometry operations serialize through Rhino's UI thread. One operation at a time.
- Grasshopper operations go through the C# companion via P/Invoke — there is no direct GH API in C++.

### RookChat ownership and operation

RookChat has one ACP-backed implementation; ChatRunner is not a backend or fallback.
The Python service directly owns one Prime process and ACP connection per open
conversation. It owns prompt correlation, sending `session/cancel`, cleanup,
runtime identity, durable association, and bounded presentation. Prime owns its
transcript, reasoning, goals, compaction, model context, and semantic completion.

Prime exclusively owns authentication. RookChat neither reads nor forwards the
legacy Rook `.env` credentials. If authentication is missing, instruct the user to
open Prime interactively and run `/login`; do not present `/login` as usable inside
RookChat ACP.

Creation may request a fully qualified model and one supported reasoning value.
After creation those controls are read-only. Reopen supplies no model or reasoning
override and verifies the conversation's recorded Prime runtime before launch.

The conversation binds one Rook host generation and Rhino document serial.
Document-scoped Grasshopper observations return `ghDocumentId`; ordinary mutations
must send that value as `expectedGhDocumentId`. Explicit document transitions are
allowed and return the resulting active ID. RookChat target custody does not claim
to sandbox arbitrary code authored into Rhino or Grasshopper.

Durable data is outside replaceable application payloads:

- `%LOCALAPPDATA%\Rook\data\rookchat\acp\v1\conversations`
- `%LOCALAPPDATA%\Rook\data\rookchat\acp\v1\sessions`
- `%LOCALAPPDATA%\Rook\data\rookchat\acp\v1\presentation`
- `%LOCALAPPDATA%\Rook\data\rookchat\acp\v1\claims`
- `%LOCALAPPDATA%\Rook\data\rookchat\acp\v1\workspaces`
- `%LOCALAPPDATA%\Rook\app\prime\runtimes\<runtime-id>`

Install, upgrade, repair, and release rollback preserve these roots. A retained-data
uninstall preserves the ACP data roots, but a normal uninstall may remove the
application payload and its Prime runtimes. After reinstall, a conversation whose
recorded runtime is absent returns `runtime_unavailable`; RookChat does not scan for
or substitute another runtime. A crash can leave a non-expiring `open.claim`;
reopen and delete then return `session_recovery_required` pending a separately
designed recovery action. Never infer that a failed ACP prompt rolled back Prime's
session, and never replay an uncertain Rook mutation.

## Python Dependencies

Source development of the MCP server (`rook-mcp`) requires Python 3.10+ and these
packages (installed automatically via `pip install -e`). Release installs use the
bundled CPython 3.11.9 runtime:

| Package | Purpose |
|---------|---------|
| `mcp>=1.0.0` | Model Context Protocol SDK |
| `httpx>=0.25.0` | Async HTTP client (talks to C++ plugin) |
| `dspy>=2.6.0` | Intent resolution and knowledge consolidation |
| `litellm>=1.0.0` | Model-agnostic LLM routing for agents |
| `mabwiser>=2.7.0` | Multi-armed bandit for knowledge retrieval |
| `python-dotenv>=1.0.0` | Environment variable loading |
| `aiohttp>=3.9.0` | Async HTTP server (chat service) |
| `networkx>=3.2` | Graph algorithms (scene graph) |
| `opencv-python>=4.8.0` | Vision processing |
| `numpy>=1.24.0` | Numerical computation |
| `Pillow>=10.0.0` | Image processing |

## Environment Variables (Optional)

| Variable | Purpose | Default |
|----------|---------|---------|
| `ANTHROPIC_API_KEY` | Powers DSPy intent resolution and agent system | None (falls back to simpler lookup) |
| `ROOK_LOG_LEVEL` | Logging verbosity | INFO |
| `DSPY_MODEL` | Model for DSPy operations | `anthropic/claude-haiku-4-5-20251001` |
| `ROOK_PLANNER_MODEL` | Model for agent planner | `claude-sonnet-4-20250514` |
| `ROOK_WORKER_MODEL` | Model for agent workers | `claude-haiku-4-5-20251001` |

Set these in `mcp_server/.env` or as system environment variables.

### Chirp components

Chirp reads `%LOCALAPPDATA%\Rook\app\chirp\.env` (its `CHIRP_HOME`) when its adapter starts,
so a key placed there works whichever process starts Chirp. Copy `.env.example` in that
folder to `.env`. A key in `mcp_server/.env` also reaches Chirp when Rook's MCP server starts
the adapter. Values already set in the environment take precedence.

| Variable | Purpose | Default |
|----------|---------|---------|
| `ANTHROPIC_API_KEY` / `OPENAI_API_KEY` / `OPENROUTER_API_KEY` / `GEMINI_API_KEY` | Credential for the model's provider (`anthropic/`, `openai/`, `openrouter/`, `gemini/` prefixes) | None: components return typed defaults with a warning |
| `CHIRP_MODEL` | Default LiteLLM model for Chirp components; replaces both built-in defaults (a component's own `model` still wins) | `anthropic/claude-opus-5` for planner components, `anthropic/claude-sonnet-5` for the other categories |
| `CHIRP_PROVIDERS` | JSON map for other OpenAI-compatible endpoints: `{"<model>": {"api_base": "...", "api_key_env": "<VAR>"}}` | None |
| `CHIRP_INFERENCE_TIMEOUT_SECONDS` | Per-call inference timeout | `300` (installer template) |

The adapter reads `.env` only when it starts, and a running adapter outlives Rhino and the
process that launched it. Set the key before you create Chirp components where you can.

To apply a changed `.env`, end the running adapter: the `python.exe` processes whose command
line is `-m chirp --rook-managed` (Task Manager → Details, or sign out and back in). The next
`chirp_create` starts a fresh adapter with the new values. **Existing components do not
reconnect by themselves:**

- Each generated component calls a fixed `http://localhost:<port>/chirp/call` address, and
  every fresh adapter gets a new OS-assigned port. This applies to any adapter restart,
  including a reboot.
- Recomputing an existing component does not start an adapter. It falls back to its frozen
  result or typed defaults, with the warning `adapter not running on localhost:<old port>`.
- To reconnect one, change the old port to the new one in its script. The new port is in the
  address a freshly created component uses, or in `%TEMP%\rook\chirp-service-<port>.json`.
  Ask your agent to read the script with `gh_set_script` (guid only) and write it back with
  both `localhost:<old port>` occurrences replaced. This keeps its wiring and its Frozen
  data. Recreating it with `chirp_create` also works, but you must rewire it, and it starts
  with no frozen results.

Tracked in [#603](https://github.com/bringfire/Rook/issues/603).

## Recovering interrupted operations in 1.9.1

When a write returns `outcome: indeterminate`, keep the original host, document and operation IDs. Inspect the affected geometry or receipt before repeating anything. A block removal can shift the remaining object indices. For a GH2 bake, use `gh2_graphroots_push` with `action="recover_receipt"`, the original `execution_id` and `recover_live=true`. Check Revit transaction receipts with `rookbim_transaction_receipt`.

For media, check `rhino_image_jobs`, `rhino_video_jobs` or `rhino_2d_to_3d_jobs` and the existing Gallery artifacts. A local job ID identifies Rook's record. Only provider evidence can confirm whether an uncertain paid submission was accepted. Avoid automatically resubmitting or switching providers while that is unresolved.

## What uninstall keeps in 1.9.1

Uninstall leaves your creative work and both user-created `.env` files in place. It removes Rook’s active Claude Code, Claude Desktop and Codex registrations. Before removing them, Rook saves custom options and environment variables in `%LOCALAPPDATA%\Rook\data\client-settings`, encrypted for the current Windows user.

Reinstalling under the same Windows account restores each client’s saved settings once when its Rook entry is absent. An existing entry takes precedence. After writing the registration, Rook removes that client’s saved copy. If the saved settings are damaged, setup warns you and uses defaults. Recheck your profile, credentials and custom data directories before resuming work.

To clear credentials after uninstall, keep your other Rook data and check these locations.

- Remove the relevant keys from `%LOCALAPPDATA%\Rook\app\mcp_server\.env` and `%LOCALAPPDATA%\Rook\app\chirp\.env`.
- Remove the corresponding `claude_user`, `claude_desktop` or `codex` settings files under `%LOCALAPPDATA%\Rook\data\client-settings`, including any `.unreadable` copy. This also clears that client’s saved preferences.
- Earlier installers may have copied credentials in plaintext to `%APPDATA%\Claude\claude_desktop_config.json.bak`. If present, remove only the Rook credentials under `mcpServers.rook.env` and keep unrelated settings. Rook 1.9.1 leaves existing backups untouched and no longer creates this file.

## Troubleshooting

| Symptom | Cause | Fix |
|---------|-------|-----|
| `rook` not in `/mcp` list | MCP config missing or wrong path | Re-run installer, or manually add to `~/.claude.json` |
| `rhino_ping` returns error | Rhino not running or plugin not loaded | Start Rhino 8 or 9 and run `ShowRookChat` to confirm the plugin loaded |
| "Connection refused" | Plugin port not discovered | Check `%TEMP%\rook\` for discovery JSON files |
| pip install fails | Python <3.10 or missing dependencies | Verify `python --version` is 3.10+ |
| Tools timeout | Rhino showing a modal dialog | Dismiss any dialog in Rhino, then retry |
| GH component not found | Wrong component name/GUID | Search `gh_library` or `gh_knowledge_query`, then pass the exact name/GUID to `gh_edit` |
| RookChat authentication missing | Prime has no usable authentication | Open Prime interactively and run `/login`; RookChat has no credential editor |
| `session_recovery_required` | A prior service did not observe its directly owned Prime process exit | Leave the claim intact; automatic recovery is intentionally unavailable |
| `target_unavailable` | The conversation's immutable Rook/Rhino target is unavailable | Restore that target or create a new conversation for a different Rhino document |
| Image preview unavailable after reopen | Original image bytes are live-only | Use the retained metadata or attach the image again in a new prompt |

## After Setup

Once verified, the default full profile is ready. Key tools to start with:

| Tool | Purpose |
|------|---------|
| `rhino_ping` | Verify connection |
| `rhino_create` | Create supported Rhino primitives through a typed route |
| `rhino_transform` | Move, rotate, or scale explicit object IDs |
| `gh_snapshot` | Read the current Grasshopper canvas state |
| `gh_edit` | One request, ordered non-transactional mutations, at most one post-mutation solve request—not an all-or-nothing transaction. Inspect `success`, `partial_success`, `edit_summary`, and scheduling fields; then verify with a fresh `gh_snapshot` and `gh_errors`. |
| `gh_library` | Resolve exact Grasshopper component names and GUIDs |
| `rhino_objects` | List objects in the Rhino document |
| `knowledge_query` | Query the knowledge graph for commands/patterns |

For full tool documentation, call `/mcp` in the AI client to list the admitted tools
with descriptions.
