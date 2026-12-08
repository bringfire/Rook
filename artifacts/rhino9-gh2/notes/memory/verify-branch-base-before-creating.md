---
name: verify-branch-base-before-creating
description: "ALWAYS verify current branch before `git checkout -b` — branching from the wrong base silently carries unmerged commits into the new branch's PR"
metadata: 
  node_type: memory
  type: feedback
  originSessionId: 26d3c6ef-14d4-425a-9953-90db510c4ee2
---

On 2026-07-02 I created `codex/lm5k-probe-slot-params` with `git checkout -b` while the checkout was still on `codex/lm5k-first-probe-summary` (not main). The new branch silently carried the unmerged summary-doc commits, and its PR (#399) merged BOTH the code fix AND an evidence doc the reviewer had explicitly said must not merge yet — violating two review directives at once (don't merge stale evidence; don't mix code and evidence PRs).

**Why:** `git checkout -b` branches from HEAD, not from main. In multi-branch sessions (worktrees + in-place branches) HEAD is often not where I assume.

**How to apply:** Before every `git checkout -b NEW`, either run `git branch --show-current` first, or make the base explicit: `git checkout -b NEW main` / `git worktree add ... main`. Also eyeball `git log --oneline origin/main..HEAD` before `gh pr create` — the commit list IS the PR content; if it contains commits I didn't author for this PR, stop.

Related: [[merge-gate-requires-explicit-approval]].

## 2026-07-04 extension — durable docs
Applies to DURABLE DOCS too: before Writing specs/plans/probes into the repo, check `git branch --show-current`; if it is an unrelated campaign branch, say so and ask where they should land. Rook 2.0 docs sat untracked in the LM5R worktree because neither side checked. (Silver lining: untracked files are not committed anywhere — relocating them to the right branch is free.)

**Stacked PRs on this repo (2026-11-20):** `bringfire/Rook` main lands PRs as squash commits. A PR stacked on another PR's branch conflicts with main once the base PR is squashed, even though the content is the same. After the base PR merges: `git rebase --onto origin/main <old base tip>`, check the tree hash is unchanged, push with `--force-with-lease=<branch>:<old tip>`, retarget the PR to main, then merge. A local `git merge-tree --write-tree origin/main <branch>` shows the conflict before GitHub does.
