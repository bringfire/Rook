---
name: astra-review-root-cause-first
description: "Astra" = OpenAI model run via the Codex CLI; when its review rounds keep producing lists, ask Astra for the connecting root issue and fix that, not finding by finding
metadata:
  type: feedback
---

"Have Astra review it, using the CLI" means: run the Codex CLI (`~/.codex/config.toml` has `model = "gpt-6.2-astra"`) as a read-only reviewer on the branch. Invocation that worked on 2026-11-20 (PR bringfire/Rook#635): `codex exec -s read-only -c model_reasoning_effort='"high"' -C <worktree> -o <out.md> - < prompt.md`. The config defaults to xhigh effort and full access, so pass both flags. `codex exec resume <session-id>` has no `-s`; use `-c sandbox_mode='"read-only"'` and check the log header says `sandbox: read-only`. A round takes about 20 to 25 minutes. See [[codex-cli-advisor-only]].

**What the user said (2026-11-20, after round 2 of Astra's review returned 18 more findings and I had started patching them one by one):** "find out what the larger connective concept or issue is from Astra's perspective and deal with that".

**Why:** each round of line-level fixes exposed the next layer (20 findings, then 18). Asked directly, Astra named two design decisions behind almost all of them and said itself that a further list would not help. Fixing those two decisions dissolved most findings at once; my own grouping of the findings had been close but I had been about to patch within the old design.

**How to apply:**
- After a review round, verify each finding against code and SDK docs before changing anything.
- If a second round returns another long list, stop patching. Resume the same Codex session and ask Astra for the root: the one or few design decisions that generate the findings, the mapping of findings to roots, the design it would consider sound, what to keep, the honest minimum claim, and which findings a caller would actually notice. Then change the design.
- My interpretation: the user wants the reviewer's own diagnosis, not my inference of it. Report where I did not follow Astra's recommendation as an owner decision (here: it preferred a constrained typed edit over a script runner, and no merge before a live check).
