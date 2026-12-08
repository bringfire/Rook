---
name: graphroots-reference
description: "GraphRoots (open graph store and spec for parametric models): Aaron decided 2026-11-22 that Rook becomes a contributor there; where the local checkout and October 2026 adoption research live; upstream state and how contributions are made"
metadata:
  node_type: memory
  type: reference
  originSessionId: 0483478b-487d-43c0-a090-a714827906ec
  modified: 2026-11-22T20:29:44.343Z
---

**GraphRoots** = open consortium standard plus .NET reference implementation of a computational graph store for parametric models (Neo4j, GraphQL API, a Grasshopper 1 GHX/GH importer, import CLI). Apache 2.0. GitHub organisation `graphroots`: `GraphRootsApi` (implementation), `GraphRootsSpec` (the specification — on 2026-11-22 a draft holding licence, governance and CLA text only), `GraphRootsViewer`.

**Decision (Aaron, 2026-11-22, in the Rhino 9 / GH2 campaign session):** "Rook should become a contributor there. I know the devs that at the core of that project." Asked right after I listed what GraphRoots lacks for GH2 (no `.ghz` importer, no relation between separate files). So: Rook's project graph follows GraphRoots' model, and the missing GH2 pieces are proposed upstream instead of kept as a private schema. Anything sent upstream (an issue, a pull request, signing the contributor agreement, talking to the maintainers) is Aaron's to do or approve — draft for Aaron, never post.

- Local inspection checkout (pinned, do not update in place): `D:\RookPipelineQualification\research\2026-10-25-adoption-extension\sources\GraphRootsApi` at `8ec1bb3` (2026-09-28) = upstream `development`.
- Start with `docs\graph-model.md` and `docs\graphql\schema.graphql`; `docs\importer-ignored-gh-data.md` lists what the importer drops. Its GH1 importer needs McNeel's `GH_IO.dll` copied from a local Rhino 8 install and never committed (`lib\README.md`).
- Earlier Rook research beside it: `…\2026-10-25-adoption-extension\ADOPTION-MAP.md` and `CONTRACTS.md` — adopt GraphRoots' graph/version model, keep Neo4j/.NET 10 out of Rook's plug-ins, do not reinterpret GraphRoots labels privately; until an extension is agreed upstream, keep Rook's extra facts as its own records that reference GraphRoots identities. A proposal; nothing was implemented or submitted.

**Upstream on 2026-11-22 (public GitHub; will go stale — re-read before relying on it):** open PR 6 / issue 5 separates the store contract from Neo4j so backends can be swapped (shared contract tests, backend chosen by `GRAPHROOTS_STORE`; stated aim: scale to very many Grasshopper models, candidate = snapshot blobs + relational catalogue + corpus search index). Open PR 4 adds `compareDocuments` and a per-component `gh.stateHash`. Open issue 1 proposes two new core relationships (`EXPANDS`, `MAPS_TO`) — the pattern a new relationship proposal follows (written issue, schema version bump). No GH2 work visible in any branch, issue or PR. Spec contributions need a signed OWF contributor agreement (individual via CLA Assistant on the first PR; an entity form signed by an authorised representative when contributing for a company); normative changes start as an issue; the group meets every two weeks.

**How to apply:** before designing any graph schema for Grasshopper definitions in Rook, read the GraphRoots model and the current upstream issues first; shape GH2 additions as proposals in their vocabulary. See [[rhino9-gh2-campaign]].
