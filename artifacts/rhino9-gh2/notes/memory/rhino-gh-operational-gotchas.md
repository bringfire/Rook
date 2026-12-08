---
name: rhino-gh-operational-gotchas
description: Durable Rhino/GH HTTP-bridge and RhinoCommon block-tool gotchas hit during development.
metadata: 
  node_type: memory
  type: reference
  originSessionId: 140df13c-9b84-427b-8056-a07837e60567
  modified: 2026-11-19T22:01:16.768Z
---

Durable operational gotchas (extracted from completed Feb-2026 work; code is otherwise the source of truth).

**HTTP bridge / GH snapshot:**
- Rhino HTTP bridge wraps responses in `{"success": bool, "data": {...}}` — direct HTTP callers must unwrap.
- Rhino's UI thread blocks during a `.gh` file open → the next HTTP request times out. Fix: retry with backoff + a pre-open sleep.
- `gh_snapshot` is resilient to broken/placeholder components (per-component try/catch in `TakeSnapshot`).

**Block tools (RhinoCommon version quirks):**
- `ModifyGeometry(idef.Index, geomList, attrsList)` changes object properties inside block definitions (layers, materials, colors, names, user strings).
- `InstanceDefinition` has NO `SetUserString`/`GetUserStrings` in our RhinoCommon version. Workaround: `doc.Strings` table with section `RookBlock::{blockName}`.
- `InstanceDefinition.GetBoundingBox()` doesn't exist — compute from objects.
- `ObjectTable.Transform()` returns `Guid` in net7.0 vs `bool` in net48 — discard the return value.
- Purge timing: Rhino's `InstanceDefinitions` enumeration is stale immediately after `Purge()`/`Compact()`. Count BEFORE purging, derive remainder via subtraction.

**Tool exposure:**
- `INTERNAL_GH_TOOLS` was removed entirely from `list_tools()` — agents need direct creation tools since `gh_execute_intent` (DSPy) isn't HTTP-dispatchable. See [[capability-index-progressive-disclosure-campaign]] for the successor approach to tool exposure.

**Live verification when more than one Rhino is open (observed 2026-11-18, installed Rook 1.7.0):**
- After `rhino_workbench_launch` + `rhino_set_active_instance`, later MCP calls were once answered by the OTHER Rhino. Cause not found. Do not trust the MCP binding for mutating calls while a second Rhino is open.
- The server accepts a per-call `session: "rhino-<pid>"`, but it is not in the tool schemas, so the MCP client and `rook_tools_call` both drop or reject it.
- What worked: a private Python process (repo venv, `PYTHONPATH` = the checkout's `mcp_server/src`) calling `rook.server._mcp_tool_executor(name, {..., "session": "rhino-<pid>"})`. For pytest live tests, set `rook.targeting.set_active_target(...)` in a `pytest_sessionstart` hook.
- 2026-11-19: `ROOK_RHINO_PORT` / `ROOK_RHINO_PROCESS_ID` did NOT pin async live tests (`fresh_document` got `multiple_rhino_instances`; nothing ran in the other Rhino). A throwaway `-p` pytest plugin that wraps `rook.server._mcp_tool_executor` and adds `session` to every call did; confirm in the httpx log that every request goes to the Workbench port.
- 2026-11-19: `test_lm9b_p_*` need a CLEAN git tree; with uncommitted changes about 460 of them fail ("exact verified historical source is required"). To compare a branch with its base, check out the base commit in a real checkout (a `git archive` export breaks tests that call git) and run the same files the same way.
- `rhino_document_ops {action: "new"}` (the `fresh_document` fixture) does not clear a live document; live tests must use unique names and assert only on their own objects.
- The Workbench always loads the INSTALLED plug-in (plug-in registration is per user, not per scheme), so native C++ changes cannot be exercised live without a deploy.
