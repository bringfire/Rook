---
name: llm-tooling-standard
description: Standard for Rook tool design and review — what a tool owes the model that calls it; apply it unasked when changing or reviewing any Rook tool
metadata:
  node_type: memory
  type: feedback
  originSessionId: 501f2e3b-c00d-439b-8e03-b043bec91a83
  modified: 2026-11-19T22:38:47.746Z
---

When changing or reviewing a Rook tool (native route, MCP schema, description), judge it by what the calling model needs, and bring it up to that standard rather than stopping at the literal defect.

**What the user said (2026-11-19, PR bringfire/Rook#634, after two Astra reviews left small points open and I asked which to apply):** "think about what an LLM needs from good tooling based on what has worked for us so far. That is what we need to do, or do it better."

**Why:** The defects found in recorded agent sessions were all the same kind: the tool answered a different question than the one asked, or withheld the reason, and the agent built a wrong theory on it (unknown `type` selected 37,177 objects; a turned-off layer counted 0 objects; a hidden id failed to delete with no reason; an agent "diagnosed" undo-buffer objects holding a layer when they were live hidden objects).

**How to apply — the working list (my wording of what worked, P1–P7; the user set the standard, not this list):**
- P1. Answer the question asked or refuse; never fall back to a different answer (no "unknown filter = everything", no silently ignored or null parameter).
- P2. Say what was left out, how much, and why (`unlistedCount` + `unlistedByReason`), so "0" never reads as "nothing there".
- P3. A refusal names the cause and the next call that would work, and changes nothing: validate before the first mutation.
- P4. Vocabulary round-trips: any value a tool prints (a type name) is accepted by the tools that take it; errors list accepted values.
- P5. One name, one meaning across tools; two tools counting the same thing return the same number.
- P6. State is readable before acting: an object says enough (`mode`, `layerVisible`, `layerLocked`) that a refusal can be predicted, not discovered by trying.
- P7. Descriptions state the exclusions, not only the happy path; models read them literally.
- Also: stable response shape (fields present even when zero); opt-in for anything destructive; keep a default that callers feed into other tools.

Scope I took (my interpretation, the user did not object at the time of writing): apply the standard to the tools the current change already touches, not to every tool in the repo; list the rest as follow-ups. Related: [[authority-ledger-framework]].
