# Speckle Context & Staging Publish Guidance

Rook integrates Speckle Cloud / Enterprise models under strict principal and
document custody isolation.

## Read & Discovery (All Profiles Including `readonly`)

1. Inspect configured accounts first with `speckle_accounts`.
2. Browse `speckle_projects`, `speckle_models`, and `speckle_versions`.
3. Inspect elements with `speckle_query` and compare versions with
   `speckle_diff`. Use `speckle_status` / `speckle_lineage` to inspect local
   caches, sync journals, and remote `rook-op:<operation_id>` provenance markers.
4. Use `speckle_session_inspect` to verify document custody and active pulled
   Speckle slices or Grasshopper provenance in the bound Rhino document.

## Pulling Reference Context (`speckle_pull_context`)

- Supports `mode="rhino_ref"` with `detail="lightweight"` (bounds/wireframe)
  or `detail="full"` (`.3dm` / SGEO mesh materialization on locked reference
  layers). `gh_node` mode is reserved for a later phase.
- Pass `expected_host_generation_id` and `document_serial_number` from
  `speckle_session_inspect` when pinning a specific open document.

## Staging Registry & Publishing (`speckle_publish`)

Publishing from Rhino (`source="rhino"`) writes a standalone `.3dm` snapshot to
an **operator-authorized `rook/*` staging model** registered locally. If the
target model is not registered yet, instruct the operator (or run via CLI when
authorized):

```text
rook-mcp speckle staging list
rook-mcp speckle staging authorize-project --server <server_origin> --project <project_id> --prefix rook/
rook-mcp speckle staging create --server <server_origin> --project <project_id> --name rook/<model> --operation-id <op_id>
rook-mcp speckle staging register --server <server_origin> --project <project_id> --model <model_id>
```

### Publish Rules

- Generate a unique `operation_id` (`^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$` — no colons or periods) per logical
  publish intent. Reusing `operation_id` with identical arguments reconciles
  an interrupted upload/ingestion safely (even if Rhino closed after `PUT`);
  reusing it with different arguments or a different session fails closed
  (`operation_id_conflict`).
- Omit `ids` to publish the active Rhino selection, or pass explicit object
  GUIDs in `ids`. Pass `expected_head_version_id` for optimistic concurrency.
- If `speckle_publish` returns `status: "pending_reconciliation"`, do NOT
  generate a new `operation_id`! Re-call `speckle_publish` with the exact same
  arguments or run `rook-mcp speckle reconcile --server <server_origin> --project <p> --model <m> --operation-id <op>`.
- Owned GH2 GraphRoots (`rook.provenance.v1`) artifacts are automatically
  harvested and back-linked into `provenance.sqlite3` (`externalArtifactRefs`);
  copied user strings are excluded from back-linking.
