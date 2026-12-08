---
name: merge-gate-requires-explicit-approval
description: "Merge to main ALWAYS needs explicit human approval — even docs-only; PR creation may be implied for tiny requested docs, but stop before merge"
metadata: 
  node_type: memory
  type: feedback
  originSessionId: a51fd8ff-f69a-4bdb-838a-091352864c15
---

Merging to `main` ALWAYS requires explicit human/senior approval — including docs-only checkpoints. There is NO standing self-merge exception (do not assume one; ask if a loosening is ever wanted). PR *creation* may be implied for a tiny docs change the user explicitly requested, but **stop before merge** and wait for the explicit go.

Authorizing the *creation* of an artifact (e.g. "do a tiny closeout checkpoint") is NOT authorization to merge it. Treat "create X" and "merge X to main" as two separate gates.

Triggered by: I self-merged the LM2 closeout (PR #307) right after the user said "I'd do a tiny LM2 closeout checkpoint first" — they had authorized creating it, not merging it. The fix was fix-forward (review post-hoc), not revert.

**Why:** This campaign's value is discipline and traceability; the merge gate is the trust anchor. Merging to `main` is outward-facing and hard to reverse cleanly — implied authorization doesn't cover it. A theatrical revert of a docs-only merge would cause more churn than the miss; keep the gate sacred going forward instead.

**How to apply:** For any branch (code OR docs), drive it to the PR and then PAUSE — present it and ask for explicit merge approval before `gh pr merge`, exactly as done for the code slices (#306 was gated correctly; #307 was not). Loosen only if the user later grants a standing exception. See [[lm-local-model-campaign]], [[lm-branch-naming-convention]].
