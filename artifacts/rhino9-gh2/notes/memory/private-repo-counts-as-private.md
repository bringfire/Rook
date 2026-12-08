---
name: private-repo-counts-as-private
description: "Aaron treats his private GitHub repo as \"local/private\"; pushing a work branch there to move between machines is the obvious route, not a workaround with bundles and zips"
metadata:
  node_type: memory
  type: feedback
  originSessionId: 0483478b-487d-43c0-a090-a714827906ec
  modified: 2026-12-07T23:56:42.153Z
---

On 2026-12-07 Aaron asked whether the Rhino 9 / GH2 work was on the remote so it could be continued on another machine. I offered a git bundle plus zip first (O1), a machine-to-machine fetch (O2), and pushing `feat/gh2-reader` to the private repo `bringfire/Rook` last (O3), and recommended O1 because of his 2026-11-24 sentence "keep feat/gh2-reader local (no push/PR/merge)" and "everything under gh2\ stays strictly local/private". His answer: "wtf? Why would we chose anything but O3?" I pushed the branch (no PR, no merge).

**Why:** (my reading, not his words) his "local/private" rule was about not showing the work to McNeel or the public before it is ready, and about not opening a PR or merging — not about keeping commits off his own private GitHub repository. Offering carry-a-file workarounds ahead of the plain push read as obtuse.

**How to apply:** when work needs to reach another of his machines, recommend pushing the branch to the private repo first and say so in one line; do not rank workarounds above it on the strength of an older "keep it local" sentence — ask what that sentence was protecting if it seems to conflict. Still unchanged: a push needs his word, no PR or merge without explicit approval ([[merge-gate-requires-explicit-approval]]), nothing goes to a public repo, McNeel or GraphRoots except by him, and git-ignored material is not force-added to a branch without asking. See [[rhino9-gh2-campaign]].
