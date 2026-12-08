---
name: codex-cli-advisor-only
description: Policy — the Codex CLI is an advisor only; never invoke it with write/sandbox permissions
metadata: 
  node_type: memory
  type: feedback
  originSessionId: 47068b51-74f0-48d9-b4e2-bcbe09d90689
---

The Codex CLI (`codex exec`, `@openai/codex`) is to be used as a **pure advisor / read-only second opinion only**. Never invoke it with `-s workspace-write`, `--dangerously-bypass-approvals-and-sandbox`, or by relaxing the `[windows] sandbox` setting. Run it read-only (`-s read-only`) and apply any resulting changes yourself (Claude is the trusted editor).

**Why:** The user considers the Codex CLI "too buried to be fully trusted" with direct repo writes. When they want to grant Codex write/edit permissions, they engage Codex in the desktop app or IDE where they can supervise it interactively — not via the headless CLI.

**How to apply:** For Codex CLI runs, use `-s read-only`, capture its advice/diff suggestions, then implement them yourself after verifying. Do not change `~/.codex/config.toml` sandbox settings on the user's behalf. See [[docs-refresh-2026-06]] for the one time Codex was (with permission) allowed to patch AGENTS.md directly.
