# Slice 3 Design & Contract Spec — Grasshopper 2 GraphRoots Provenance & Interchange (`feat/gh2-slice3`)

- **Status:** Draft Rev 4 (Phase 3.0 Empirical Probe Complete; Ready for Phase 3.1)
- **Target Repo / Branch:** `c:\repos\Rook-gh2`, cut cleanly from `origin/main` @ `52a9acca` (`PR #643` Slices 1 & 2 merged) onto `feat/gh2-slice3`
- **Baseline Checkpoint (`52a9acca`, `[MEASURED]`):**
  - C# `Rook.Gh2.Tests`: `45` passed, `0` failed; `Rook.Gh2.Support.Tests`: `63` passed; `Rook.Gh2.Reader.Tests`: `341` passed, `37` skipped (`ROOK_GH2_FIXTURES`).
  - Python MCP `pytest`: `154` passed (`full: 419`, `full_with_deprecated: 422`, `readonly: 141`, `lean: 20`, `458` builtin schemas; `15` GH2 tools).
  - Python `gh2/reader-py/tests`: `466` passed, `73` skipped (`ROOK_GH2_FIXTURES`).
  - Live Rhino 9 (`9.1.26315.13001`): all 7 suites (`verify_phase_2e_e2e`, `verify_phase_2e_p5`, `verify_phase_2d`, `verify_phase_2c`, `verify_phase_2b`, `live_verify_gh2`, `verify_phase_e`) `ALL_PASSED: true`.
- **Inspected Upstream & Workspace Baselines (`[INSPECTED]`):**
  - `C:\repos\GraphRootsApi` (`development` @ `8ec1bb3`, `origin/task/refactoring` @ `e9498b4`): GraphQL Schema v2 (`GraphDbInterfaces`, `StoreLimits`, `DbExtensionProperties`), `ImportSnapshotValidator`, `GraphQlSnapshotEncoder`, `GraphQlImportClient`, `Uuid5`, `GhxSnapshotBuilder`, `GraphStore.Relations`, `docs/graph-model.md`, `docs/graphql/schema.graphql`.
  - `C:\repos\GraphRootsSpec` (`main` @ `617c2b8`): OWF CLA / governance templates.
  - `C:\repos\GraphRootsViewer` (`development` @ `51642ea`): Vite web viewer over `GraphApi` GraphQL endpoints.
  - `C:\repos\Rook-speckle` (`efbf85b3`): Strangler Fig registration conventions (`handlers/`, `dispatch_registry`, scoped bidirectional parity) & Speckle Parquet/DuckDB boundaries.
  - Local environment check: `.NET 9.0.319` installed; no local Docker daemon or `.NET 10` SDK (`GraphRootsApi` pins `10.0.300`).
- **Evidence Provenance Legend:**
  - `[MEASURED]` Verified directly in `main` @ `52a9acca`.
  - `[INSPECTED]` Verified in `C:\repos\GraphRootsApi`, `C:\repos\GraphRootsSpec`, `C:\repos\Rook-speckle`, or `c:\repos\Rook-gh2`.
  - `[PROPOSED]` New Slice 3 contracts, schemas, storage, and endpoints. Every binary `.ghz` layout & GH2 SDK behavior tagged `[PROPOSED]` **MUST** be verified empirically in **Phase 3.0** before writing offline decoders.

---

## 0. Strategic Context, Locked Decisions & Scope

### 0.1 Locked Architecture Decisions (`/grill-me` + Round 1–2 Alignment, `2026-12-09`)

| # | Decision Area | Locked Choice | Rationale |
|---:|---|---|---|
| 1 | **Repo & Upstream Strategy** | Build in `Rook` (`feat/gh2-slice3`) with clean, GraphRoots-native contracts (`gh2/graphroots-cs/`) + shared fixture corpus (`gh2/contracts/graphroots-vectors/`) + draft `GraphRootsSpec` provenance extension proposal. | Proves live Rhino 9 + offline `.ghz` end-to-end immediately while keeping the `.ghz -> ImportSnapshot` adapter clean for a later upstream PR to `GraphRootsApi`. |
| 2 | **Live vs. Offline Coverage** | Both **live Rhino 9** (snapshot + execution/bake provenance + staleness) and **clean-room offline `.ghz`** topology extraction (`Rook.Gh2.Reader` C# + `rook_gh2_reader` Python parity, zero Rhino required). | Live Rhino 9 gives runtime truth; offline C# + Python parity delivers an upstreamable GraphRoots `.ghz` importer without a Rhino license. |
| 3 | **GraphRoots Schema Alignment** | Strict **GraphRoots Schema v2** wire compatibility (`Origin = "grasshopper"`, GraphRoots UUID5 namespaces, Neo4j-safe scalar / flat-scalar-array incl. `[]` / JSON-string `gh2.*` extensions + `gh.clusterVersionId`) PLUS companion `rook.graphroots.provenance/1` contract. | Matches `ImportSnapshotValidator` + `DbExtensionProperties` normalization identically so stock `GraphRootsApi` & `GraphRootsViewer` ingest GH2 graphs on Day 1. |
| 4 | **Baked Rhino Object Stamping** | Caller-assigned `execution_id` BEFORE dispatch, deterministic `aid` (`artifact_id`) in `rook.provenance.v1` (`<= 512` serialized UTF-8 bytes, fallback to fixed-size pointer) stamped by **default** on `gh2_bake` (`stamp_provenance: false` opt-out), durable pending receipts until SQLite ack, and uniform byte-bounded receipt/snapshot paging. | Eliminates lost-response orphans (even with `stamp_provenance=false`), idempotently recovers late `504` / `413` / dropped-response bakes without rebaking geometry, and resolves Undo/copied objects unambiguously via `aid`. |
| 5 | **Three-Role Storage Architecture** | **SQLite (WAL)** (`<data_dir>/provenance.sqlite3`, reusing `gh2_index/storage.py:resolve_data_dir`) with atomic `BEGIN IMMEDIATE` writes and strict sidecar-safe `mode=ro` (`&immutable=1` when no `-wal` exists) reads; **GraphRootsApi (Neo4j)** via GraphQL `importSnapshot` as first-class sync target; **DuckDB** dedicated to immutable Speckle Parquet bundles (`Rook-speckle`). | Prevents exclusive DuckDB file-lock errors across concurrent processes, prevents `readonly` queries from creating `-wal`/`-shm` sidecars, and preserves Neo4j graph traversals (`matchSubgraph`, `path`, `BASED_ON`). |
| 6 | **MCP Surface & Strangler Fig Registration** | Extend `gh2_bake` (`execution_id`, `stamp_provenance` default `true`) + add **3 single-purpose tools** (`gh2_graphroots_snapshot` [`readonly`], `gh2_graphroots_push` [`full`], `gh2_provenance` [`readonly`]) registered in `mcp_server/src/rook/handlers/gh2_graphroots.py` with single policy-overridden `resolve_tool_route`, strict read ambiguity refusal, and extended `DispatchContext`. Total GH2 tools: `18` (`full: 422`, `full_with_deprecated: 425`, `readonly: 143`, `lean: 20` unchanged, `461` builtin schemas). | Ensures live calls never pick the wrong Rhino instance, follow-up paged calls stay pinned to `(port, verified_instance)`, offline calls run with Rhino closed, and `collect_wire_dispatch_evidence()` matches runtime `TOOL_HANDLERS`. |
| 7 | **Lineage Scope** | Object-level and data-tree branch-level lineage (nullable address columns, `aid` lookup, `Replace` deletion tracking, Rhino Undo live state evaluation, `output_geometry_sha256`, copied-object lookup), plus reserved `externalArtifactRefs` slot. | Complete Rhino↔GH2 provenance & staleness without premature coupling to `Rook-speckle` or Brep face-level tracking. |

### 0.2 Policy Continuity & Astra Review Charter
- Retains the **Capability-First Posture** (`2026-12-07` / `2026-12-08`): opt-in `trusted-roots.json` containment (fail-closed if configured & malformed/empty; Rook config self-protection always active), no solve-time OS file locks.
- **Review Cadence (`AGENTS.md`):** Up to **3 automatic Astra review rounds** (fixing valid findings between rounds); **Round 4+ requires explicit user approval**. Triage strictly by real user likelihood × blast radius vs. long-term maintainability.

### 0.3 Non-Goals for Slice 3
- **No** Brep face/edge-level split/merge feature tracking (`F01` correspondence) — deferred to its own dedicated slice.
- **No** cross-branch dependency on `Rook-speckle` (`externalArtifactRefs` stays an inert JSON array slot).
- **No** modifications inside `C:\repos\GraphRootsApi`, `C:\repos\GraphRootsSpec`, or `C:\repos\GraphRootsViewer` during Slice 3.
- **No** breaking changes to Slice 1's `rook.gh2.inspection/2` contract, `projects/<project_id>/index.sqlite3`, or Rhino 8's native HTTP route table / binaries.
- **No** nested cluster editing, GH2 canvas screenshots/layout tools, `gh2_knowledge_query` (Slice 4), installer packaging, or promotion of GH2 tools into `lean` (`20`).

---

## 1. GraphRoots Schema v2 Exact Wire & Mapping Contract

### 1.1 Exact `ImportSnapshot` Casing, Limits, Foreign Keys & Extension Constraints (`[INSPECTED]`)
Verified directly against `GraphStore.cs:11` (`StoreLimits.cs:12` on `origin/task/refactoring`), `ImportSnapshot.cs`, `ImportSnapshotValidator.cs`, `DbExtensionProperties.cs`, `GraphQlSnapshotEncoder.cs`, `GraphQlImportClient.cs`, and `docs/graphql/schema.graphql`:

1. **Portable JSON vs. GraphQL Input Casing:**
   - **Portable `ImportSnapshot` JSON:** always includes all 10 arrays (`[]` if empty):
     `documents`, `nodes`, `ports`, `edges`, `groupMemberships`, `nests`, `libraries`, `libraryVersions`, `nodeTypes`, `usedBy`.
   - Core string tokens in portable JSON match GraphRoots C# constants: `Origin = "grasshopper"`, `Kind = "Operator" | "Parameter" | "Group" | "Annotation" | "Cluster"`, `Direction = "In" | "Out" | "Both"`, and `extensions = { "gh2.majorVersion": 2, ... }` omitting `null` values (`GraphQlSnapshotEncoder.cs:192`).
   - **GraphQL `ImportSnapshotInput` wire format (`GraphQlSnapshotEncoder`):**
     - Encodes enums uppercase: `origin: "GRASSHOPPER"`; `kind: "OPERATOR" | "PARAMETER" | "GROUP" | "ANNOTATION" | "CLUSTER"`; `direction: "IN" | "OUT" | "BOTH"`.
     - Encodes `extensions` using SDL type `ExtensionPredicateInput` (`schema.graphql:488`): `[{ "key": "<prefix>.<localName>", "equals": <scalar-or-flat-scalar-array> }]` (`GraphQlSnapshotEncoder.cs:194`), omitting top-level `null` extension values.
     - `GraphQlImportClient` **MUST** inspect top-level JSON `"errors"` even on HTTP `200` (`GraphQlImportClient.cs:78`) and fail cleanly with the GraphQL code/message.

2. **Exact `ImportSnapshotValidator` Invariants (shared identically by C# & Python validators):**
   - **Root constraint:** Exactly `1` `Document` with `isNested != true`. Every `versionId` / `parentVersionId` / `childVersionId` must be a non-empty valid `Guid`.
   - **Entity count cap:** `nodes.Count + ports.Count + edges.Count <= 100_000` (`GraphStore.MaxDenseGraphEntities` / `StoreLimits.cs:12`), counted across the entire snapshot **including nested cluster documents**.
   - **Unique composite equality keys:** Document `(documentId, versionId)`; Node `(versionId, nodeId)`; Port `(versionId, portId)`; Edge `(versionId, sourcePortId, targetPortId)` (`sourcePortId != targetPortId`); Library `(origin, libraryId)`; LibraryVersion `(origin, libraryId, version, assemblyVersion ?? "")`; NodeType `(origin, typeId)`.
   - **Complete foreign-key parity (`ImportSnapshotValidator.cs:60-170`):**
     - **Every `Node`** (including `Group` and `Annotation`) requires non-blank `documentId`, valid non-empty `versionId` in `documents`, non-blank `typeId`, and matching `(origin, typeId)` in `nodeTypes`.
     - **Every `Port`** requires existing `(documentId, versionId)` and `(versionId, nodeId)`.
     - **Every `Edge`** requires existing `(documentId, versionId)` and existing `(versionId, sourcePortId)` + `(versionId, targetPortId)`.
     - **Every `GroupMembership`** requires existing `(versionId, memberNodeId)` and `(versionId, groupNodeId)` where group node has `Kind == "Group"` and `memberNodeId != groupNodeId`.
     - **Every `Nest`** requires existing parent `(parentDocumentId, parentVersionId)` and child `(childDocumentId, childVersionId)`.
     - **Every `LibraryVersion`** requires existing `(origin, libraryId)` in `libraries`.
     - **Every `NodeType` library link:** if `libraryId`, `version`, OR `assemblyVersion` is non-blank, **both** `libraryId` and `version` must be non-blank AND match an existing `(origin, libraryId, version, assemblyVersion ?? "")` in `libraryVersions` (`ImportSnapshotValidator.cs:159-170`: a `NodeType` with only `assemblyVersion` and no `libraryId` is **rejected**!).
     - **Every `UsedBy`** requires both an existing `(origin, libraryId, version, assemblyVersion ?? "")` in `libraryVersions` and an existing `(documentId, versionId)` in `documents`.

3. **Exact `DbExtensionProperties.cs` Normalization Rules (`DbExtensionProperties.cs:21-126`):**
   - **Key regex:** `^[a-z][a-z0-9]*\.[A-Za-z0-9][A-Za-z0-9._-]*$`.
   - **Case-insensitive collision check:** Neither full key nor trailing segment after last `.` may collide case-insensitively with any core property of that entity (`Id`, `DocumentId`, `VersionId`, `Origin`, `Name`, `NickName`, `Kind`, `TypeId`, `Source`, `Language`, `Text`, `Locked`, `X`, `Y`, etc.) or `ReservedNames` (`schemaVersion`, `createdAt`, `updatedAt`, `ElementId`, `Labels`, `Type`, `StartNodeElementId`, `EndNodeElementId`, `Extensions`). Slice 3 therefore uses **`gh2.extractionSource`** (`"live_rhino9"` | `"offline_ghz"`), never `gh2.source`.
   - **Allowed extension value types:**
     - `string`, `bool`, numeric (`double`), `Guid` (`"D"` string), OR **1-D array (including empty array `[]`!)** of non-null scalars with **NO** `null` elements, **NO** nested objects, and **NO** nested arrays (`DbExtensionProperties.cs:111-123`).
     - Any structured object (modifiers, slots, persistent data summary, slider/script metadata) is serialized explicitly as a compact UTF-8 JSON `string` under a `*Json` key. Top-level `null` extension values are omitted.

### 1.2 Content-Addressed `VersionId` & Shared Cluster Identity (`Uuid5.cs`, `Inspector.cs:589-612`)
Uses RFC 4122 SHA-1 UUIDv5 (`Uuid5.cs` / `gh2_index/identity.py:uuid5_bytes`):

1. **Root `Document.VersionId` (`ns = 65BA840B-4FC0-4EC0-86D4-CF9226B23895`):**
   - **`"file_bytes"` basis:** Set ONLY when `Document` is opened via `gh2_document(open)` or saved directly to the document's own path via `gh2_document(save)` (`Gh2Handlers.Document.cs:577`), hashing the exact `.ghz` bytes opened or saved (stored on `TrackedDocRecord.LastKnownFileBytesSha256` / `LastKnownFileVersionId` / `LastKnownFilePath`, invalidated to `"canonical_live_graph"` upon any subsequent edit/undo/redo). Calling `gh2_document(save_copy)` writes a snapshot copy to disk without altering `TrackedDocRecord`'s live locator/version basis (`changed: false`), returning `{ savedCopyVersionId, savedCopySha256 }` separately.
   - **`"canonical_live_graph"` basis:** Deterministic canonical UTF-8 JSON (`"R"` invariant floats, sorted keys/GUIDs) over sorted `nodes` (incl. `X`/`Y`, `Locked`, `Hidden`, `gh.clusterVersionId`, `Source`/`Language`, `Text`, group colours/borders), sorted `ports` (incl. `Access`, canonical modifier tuples, full input/ref digest), sorted `edges` (incl. `wireOrder`), sorted `groups` (incl. sorted `memberIds` & exported group settings), and sorted `libraryVersions`.
2. **Nested & Shared Cluster `VersionId` (`ns = E375A37E-75CD-4384-9506-BA3FF670A199`):**
   - **Shared Cluster Carrier Resolution & Boundary Mapping (Verified in Phase 3.0):**
     - Offline (`.ghz` / `Inspector.cs:612`): carrier `Cluster` carries `InnerDocument` alongside `InnerDocumentHash` (`Guid128`); hash-only shared `Cluster` instances omit `InnerDocument` and carry the same `InnerDocumentHash`, binding via `CarrierInScope(hash)` to that carrier's resolved `(childDocumentId, childVersionId)`. Note: Phase 3.0 fixed `gh2/contracts/examined-types-table.json` (`Cluster` `obj/Parameters/in/i[*]/Nomen | SortKey` -> `"optional"`) after Rhino 9 omitted `SortKey` on a cluster wrapping `NumberParameter`.
     - Live Rhino 9: `Cluster` does **not** expose `InnerDocumentHash` as a CLR property in live memory, and after `.ghz` save/reopen each `Cluster` instance gets a cloned `InnerDocument` with distinct `Document.Identity` while preserving `c.EntangledClusters` and identical inner object structure/IDs. Therefore, live exporters group shared clusters via `Cluster.EntangledClusters` and hash canonicalized inner-document contents (`"canonical_live_graph"`) — never `cluster.InnerDocument.Identity` — to compute shared `gh.clusterVersionId` / `childVersionId`.
     - Boundary ports on each parent `Cluster` node map to/from inner `Listen` (`ClusterBoundary=1`) and `Shout` (`ClusterBoundary=2`) mediators via `CustomValues["__cluster"]` (`Typ=11` `Guid128` -> inner mediator `InstanceId`), emitted as `gh.clusterParamMap` (`outerGuid=innerGuid;...`) plus `gh.clusterSourcePortId` / `gh.clusterTargetPortId` on boundary-crossing `Edges` (`GhxSnapshotBuilder.cs:461-462`).
   - Every `Cluster` node carries **`gh.clusterVersionId`** (`WellKnownExtensionKeys.ClusterVersionId`, preserved even when `include_extensions=false`) matching its target child `Document.VersionId`, and `(parentDoc) -[:NESTS]-> (childDoc)` is emitted cleanly (deduplicated once per `(parentDocId, parentVersionId, childDocId, childVersionId)` so `GraphStore.Relations.cs:174` resolves from **every** parent instance).

### 1.3 Complete GH2 → GraphRoots v2 Mapping & Honesty Rule

| GH2 Entity | GraphRoots v2 Core Fields | Extensions (`gh.*` + strictly typed `gh2.*`) |
|---|---|---|
| Root / Nested `Document` | `Origin = "grasshopper"`, `DocumentId = Document.Identity:D`, `VersionId = <UUID5>`, `FileName`, `FilePath`, `IsNested`, UTC file timestamps | `gh2.majorVersion` (`double`: `2`), `gh2.extractionSource` (`"live_rhino9" \| "offline_ghz"`), `gh2.versionBasis` (`"file_bytes" \| "canonical_live_graph"`), `gh2.fileSha256` (`string`), `gh2.formatVersion` (`double`: `2`, offline) |
| Component / Script / Listen / Shout / Cluster | `Node`: `NodeId = InstanceId:D`, `TypeId = TypeId:D`, `Kind = "Operator" \| "Cluster"`, `Name`, `NickName`, `Locked`, `X`/`Y`, `Source` + `Language` (scripts) | `gh.clusterVersionId` (`string` GUID on `Cluster`, retained even if `include_extensions=false`), `gh.clusterParamMap` (`string`: `outerGuid=innerGuid;...` pairs on `Cluster`, `GhxSnapshotBuilder.cs:256,265`), `gh2.hidden` (`bool`), `gh2.modifiersJson` (`string`), `gh2.listenSlotsJson` (`string`), `gh2.shoutConfigJson` (`string`), `gh2.dataFileConfigJson` (`string`), `gh2.scriptSignatureJson` (`string`) |
| Floating `AbstractParameter` | `Node`: `Kind = "Parameter"`, `TypeId`, `Name`, `NickName`, `Locked`, `X`/`Y`; **+ 1 synthetic `Port`** (`PortId = NodeId`, `Direction` from `EDGE` incidence) | `gh2.hidden` (`bool`), `gh2.modifiersJson` (`string`), `gh2.persistentDataJson` (`string`), `gh2.rhinoReferenceIds` (`string[]`), `gh2.sliderConfigJson` (`string`), `gh2.panelText` (`string`), `gh2.toggleValue` (`bool`), `gh2.colourHex` (`string`) |
| Component `IParameter` | `Port`: `PortId = param.InstanceId:D`, `NodeId = parent.InstanceId:D`, `Name`, `Direction = "In" \| "Out"`, `Access = "item" \| "list" \| "tree"` | `gh2.hidden` (`bool`), `gh2.modifiersJson` (`string`), `gh2.persistentDataJson` (`string`), `gh2.typeHint` (`string`) |
| Wire | `Edge`: `SourcePortId`, `TargetPortId`, `SourceName`, `TargetName` | `gh.clusterSourcePortId` (`string`), `gh.clusterTargetPortId` (`string`), `gh2.wireOrder` (`double`) |
| `GroupObject` | `Node`: `Kind = "Group"`, `TypeId = Gh2GroupTypeGuid:D`, `Name`, `NickName`, `X`/`Y`; `GroupMembership` `(VersionId, memberNodeId, groupNodeId)` | `gh2.groupColour` (`string`), `gh2.groupBorder` (`string`) |
| `Library` / `NodeType` / `UsedBy` | `Origin = "grasshopper"`, `LibraryId`, `Version`, `AssemblyVersion`; well-known `Grasshopper2 Core` library/version backing built-in operators, parameters, scripts, groups & annotations | — |

**Honesty Rule:** Offline `.ghz` extraction emits only archive-recorded values (never fabricating uncustomized K1 catalogue display names). Reopen parity compares **reproducible archive fields** (`VersionId`, `DocumentId`, `NodeId`, `TypeId`, `Kind`, `NickName`/`UserName`, `PortId`, `Direction`, `Access`, `Edge`, `GroupMembership`, `Nest`, `gh.clusterVersionId`, `gh.clusterSourcePortId`/`TargetPortId`, `Locked`, `Hidden`, `Modifiers`, `Source`/`Language`, `Libraries`).

---

## 2. Companion Provenance, Durable Receipts & Staleness (`rook.graphroots.provenance/1`)

### 2.1 Caller-Assigned `execution_id`, Durable Pending Receipts & Byte-Bounded Paging
Because `Gh2Handlers.Bake.cs:932` trims responses under `262,144`–`900,000` bytes, `GrasshopperProxyHandler.cpp:485,2765` enforces a `1 MiB` callback response cap (`413` with `changed=true` on overflow), and `Gh2Handlers.Bake.cs:671` completes slow bakes asynchronously after HTTP `504`:

1. **Pre-dispatch caller `execution_id`, in-flight reservation & durable replay lookup:**
   - MCP generates a fresh UUIDv4 `execution_id` **before** dispatching `POST /gh2/bake` (unless caller explicitly provides a valid UUID `execution_id`) and sends it in the request JSON.
   - `Rook.Gh2` reserves caller `execution_id` atomically in `Gh2OperationRegistry` **before** entering bake/mutation (`Gh2OperationRegistry.cs:61,84`):
     - If an operation with the same `execution_id` is currently **in-flight**, return the active operation descriptor (`inFlight: true`, `executionId`, `operationId`, HTTP `202` / `409` pollable via `gh2_status`) without launching a second bake.
     - If that `execution_id` has already completed (`Gh2ExecutionReceiptStore` memory cache, unacknowledged `<data_dir>/pending-receipts/<execution_id>.json`, OR durable committed-ID ledger index checked across restarts in `<data_dir>/committed-executions.db` / `provenance.sqlite3`), return the prior receipt (`replayed: true, changed: false`) without rebaking geometry — even after SQLite acknowledgement + pending-file removal + Rhino restart!
2. **Durable pending-receipt persistence until SQLite acknowledgement:**
   - Upon UI-thread bake commit (inline `200`, `413` overflow, or late `onLateComplete` after `504`), `Rook.Gh2` records `execution_id` in the durable committed-ID set AND writes the full untrimmed `ExecutionReceipt` (`executionRecord`, all `bakedArtifacts[]`, `deletedRhinoGuids[]`, `inputsSnapshot`, `rhinoRefsSnapshot`) atomically (temp write + replace) to **`<data_dir>/pending-receipts/<execution_id>.json`** AND caches it in `Gh2ExecutionReceiptStore` (`256` LRU). It also attaches `executionId` and `receiptComplete: false` on `Gh2OperationRecord` (`gh2_status`).
   - Once MCP idempotently commits the receipt to SQLite (`BEGIN IMMEDIATE`), MCP deletes `<data_dir>/pending-receipts/<execution_id>.json` (or calls `POST /gh2/provenance-check(action="ack_execution_receipt", execution_id)` when running cleanly against live Rhino 9). If the HTTP response was **dropped completely** (`stamp_provenance=false` or `true`), MCP recovers the exact execution via `<data_dir>/pending-receipts/<execution_id>.json` or `fetch_execution_receipt(execution_id)` using its pre-dispatch `execution_id` — **never rebaking**!
3. **Single completeness flag & uniform byte-bounded paging (`<= 512 KiB` envelope+row cap):**
   - Replace all mixed flags with one boolean: **`receiptComplete`** (`true` iff the response contains the full untrimmed receipt; `false` triggers MCP receipt assembly).
   - `POST /gh2/provenance-check(action="fetch_execution_receipt", execution_id, cursor)` pages **every** variable-length section (`executionHeader`, `inputs`, `rhinoRefs`, `deletedRhinoGuids`, `bakedArtifacts`) cleanly within a strict `<= 512 KiB` serialized envelope+row budget per page; whenever **any single complete row plus its response envelope exceeds `512 KiB`**, `Rook.Gh2` falls back cleanly to disk-backed `<data_dir>/pending-receipts/<execution_id>.json` transfer or returns explicit bounded `413 single_item_too_large` (never hitting or waiting for the `1 MiB` native cap).
   - `POST /gh2/graphroots-snapshot` captures an immutable in-memory snapshot handle keyed by `(snapshotToken, docIdentity, versionId, epoch)` on page 0 (LRU 8, 60s TTL) and binds all follow-up section pages across **all 10 GraphRoots arrays** (`documents`, `nodes`, `ports`, `edges`, `groupMemberships`, `nests`, `libraries`, `libraryVersions`, `nodeTypes`, `usedBy`) within the same `<= 512 KiB` envelope+row cap to `snapshotToken` (returning `409 snapshot_cursor_expired` if evicted or doc mutated mid-transfer, and disk-file fallback or explicit `413 single_item_too_large` if a single node/script row+envelope exceeds `512 KiB`).
4. **Write-capable recovery path:** `gh2_graphroots_push` supports `action="recover_receipt"` (`execution_id` optional — recovers specific or all unacknowledged `<data_dir>/pending-receipts/*.json` / live `execution_id` into `provenance.sqlite3`), giving callers a `full`-only write recovery path after `retryable_busy` or dropped HTTP responses while keeping `gh2_provenance` 100% read-only.

### 2.2 Stamped `aid` Pointer (`rook.provenance.v1`) & Final-Byte `<= 512` Cap
For each baked Rhino object, `Rook.Gh2` computes deterministic `aid` (`artifact_id = Uuid5(executionId + ":" + rhinoObjectGuid:D)`) and stamps `"rook.provenance.v1"` inside the Rhino undo transaction right after `BakeKey.HarvestFromObject`, calling `ro.CommitChanges()` while preserving native `BakeKey` user data (default `stamp_provenance: true`, opt-out `false`):

```json
{
  "v": 1,
  "doc": "4f8e1a2c-...",
  "ver": "9c21d4e0-...",
  "exec": "0194b7f2-...",
  "aid": "c840a11b-...",
  "node": "7a31b800-...",
  "port": "7a31b800-...",
  "path": "{0;1}",
  "idx": 2,
  "bk": "facade_ribs"
}
```

- **Strict serialized UTF-8 byte cap (`<= 512` bytes):** Measured on the **final JSON UTF-8 byte count** (accounting for JSON escaping of control chars/Unicode):
  1. Serialize full stamp above (omitting `path`/`idx`/`bk` when null); if `Encoding.UTF8.GetByteCount(json) <= 512`, stamp it.
  2. Otherwise drop `bk`; if still `> 512` bytes, drop `path`/`idx`; falling back deterministically to the fixed-size canonical pointer `{"v":1,"doc":"...","ver":"...","exec":"...","aid":"..."}` (~`215` ASCII UTF-8 bytes — guaranteed `<= 512`).
  3. Full `bakeKey`, `tree_path`, and `leaf_index` remain stored in SQLite `baked_artifacts`.
- **Failure semantics:** If `SetUserString`/`CommitChanges()` fails, record `stamped_userstring = 0`, populate `stamp_error`, and append to `stampWarnings[]`. On Rhino `Undo`, Rhino rolls back both object creation and attribute cleanly.

### 2.3 SQLite WAL Provenance Ledger (`<data_dir>/provenance.sqlite3`)
Reuses `gh2_index/storage.py:resolve_data_dir()` (`<data_dir>/provenance.sqlite3`).

- **Single-transaction writer:** `PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;` wrapping `graph_snapshots` + `executions` + `baked_artifacts[]` + `superseded_by_execution_id` updates inside **one `BEGIN IMMEDIATE ... COMMIT` transaction**. Returns `"ledger_status": "retryable_busy"` (leaving pending receipt intact on disk for `recover_receipt`) if `SQLITE_BUSY` occurs.
- **Sidecar-safe strict `readonly` opener (`gh2_provenance`, `gh2_graphroots_snapshot`):**
  1. If `provenance.sqlite3` does not exist -> return clean empty / `"unknown_ledger_missing"` without creating directory or file.
  2. Check for `<db>-wal` / `<db>-shm` sidecars **before** connecting:
     - If no `-wal` file exists (cleanly checkpointed after writers closed) -> open via `sqlite3.connect(f"file:{path.as_posix()}?mode=ro&immutable=1", uri=True)` (**zero** `-wal`/`-shm` sidecars ever created, even in writable directories!).
     - If an active `-wal` exists -> open via `sqlite3.connect(f"file:{path.as_posix()}?mode=ro", uri=True, timeout=5.0)` so all committed WAL frames remain visible.
  3. Schema stays identical to Rev 2 (`graph_snapshots` keyed by `(doc_id, version_id, extraction_source)` preferring `"live_rhino9"` and disclosing source; `executions` storing `version_basis`, `source_file_path`, `source_file_sha256`, full `inputs_digest_sha256`, `rhino_refs_json`, `deleted_rhino_guids_json`; `baked_artifacts` storing `artifact_id` PK, nullable `tree_path` & `leaf_index`, `output_geometry_sha256`, `stamped_userstring`, `stamp_error`, `external_artifact_refs_json`, and `superseded_by_execution_id` scoped to `(rhino_doc_serial, doc_id, port_id, bake_key)`).

### 2.4 Copied-Object `aid` Lookup, Undo Freshness & Output Hashing (`check_staleness`)
- **Primary lookup keys:**
  1. When `rook.provenance.v1` is present on a Rhino object, parse **`aid`** (primary key in `baked_artifacts`) -> uniquely identifies the artifact row even if `tree_path`/`leaf_index` were null/elided or the object was copied into a different `.3dm` with a new `rhino_object_guid` (`matchSource: "userstring_copy"` when GUID != stored `rhino_object_guid`). Fallback to `rhino_object_guid` when `stamp_provenance=false` (`matchSource: "guid_ledger"`).
  2. When SQLite lacks `exec`/`aid` (e.g. `.3dm` opened on another workstation) -> return `"status": "unknown_ledger_missing"` with the full parsed pointer (`doc`, `ver`, `exec`, `aid`, `node`, `port`, `path`, `idx`).
- **Rhino Undo & Supersession Freshness Semantics:**
  - Supersession (`superseded_by_execution_id != NULL`) is returned as separate metadata (`supersededInLedger: bool`, `supersededByExecutionId`) and ONLY sets `"stale"` with `"superseded_by_rebake"` when checking a **deleted/replaced GUID** OR when an active newer rebake currently owns that `bakeKey` in live `RhinoDoc`.
  - When Rhino `Undo` restores the original baked object after a `Replace` bake, live freshness is evaluated strictly against the **restored live object's own execution** (`ver == currentVersionId`, `inputs_digest_sha256`, live `rhino_refs` geometry hashes, and `output_geometry_sha256 == liveOutputGeometrySha256`) — reporting `"fresh"` if unmodified (alongside `supersededInLedger: true`), or `"stale"` with concrete change reasons if the GH2 graph/inputs/outputs changed!
- **Full Hashing & Honest `fileMatches` Reporting:** `inputs_digest_sha256` hashes all inputs/modifiers/refs cleanly (never 5-item samples). Offline `.ghz` staleness computes `fileMatches` strictly by comparing current bytes at `source_file_path` against recorded `source_file_sha256` (`true` if equal, `false` if modified/missing, `null` when `version_basis == "canonical_live_graph"` or `source_file_path` unset). Even when `fileMatches == true`, if `rhino_refs_json` is non-empty or `version_basis == "canonical_live_graph"`, offline staleness returns `"unknown_source_unloaded"` with explicit `reasons: ["rhino9_not_running", "live_inputs_unverified"]` (never fabricating `"fresh"` or `fileMatches: true` without hashing the file).

---

## 3. Strangler Fig Registration, Dynamic Targeting & Native Rhino 8 Isolation

### 3.1 C# Solution Layout & Rhino 8 Native Route Isolation
1. **`gh2/graphroots-cs/Rook.Gh2.GraphRoots/` (`net8.0`, standalone & upstreamable):** Models, `Uuid5`, `ImportSnapshotValidator` (complete FK & `NodeType` checks), `GraphQlSnapshotEncoder`, `Gh2TopologySnapshotMapper` + `Rook.Gh2.GraphRoots.Tests`.
2. **`src/Rook.Gh2/`:** `Gh2ExecutionReceiptStore` (LRU + `<data_dir>/pending-receipts/` atomic files), `Gh2Handlers.GraphRoots.cs` (`POST /gh2/graphroots-snapshot` with `snapshotToken` paging, `POST /gh2/provenance-check` with `fetch_execution_receipt`, `ack_execution_receipt`, `verify_objects`), `Gh2Handlers.Bake.cs` (caller `execution_id` idempotency, `stamp_provenance`, `aid`, bounded stamp, `receiptComplete`), `Gh2Handlers.Document.cs` (`save` vs `save_copy` file-identity separation).
3. **`src/RookNative/` (`RookServer.cpp`, `GrasshopperProxyHandler.{h,cpp}`):**
   - Register `POST /gh2/graphroots-snapshot` and `POST /gh2/provenance-check` in `CRookServer::RegisterRoutes()` **strictly inside `if (GetRhinoHostMajorVersion() >= 9)`** (`RookServer.cpp:2311` helper already exists!) — guaranteeing **zero changes** to Rhino 8's HTTP route table as well as `capabilities`, verified explicitly in tests for both route presence (`404` on Rhino 8) and capability summary!

### 3.2 Python Package, Strangler Fig Startup Owner & Mode-Aware Routing
1. **Package (`mcp_server/src/rook/gh2_graphroots/`):** `models.py`, `validator.py`, `graphql_client.py` (allowlisted in `test_native_origin_guard.py`; loopback HTTP default `http://127.0.0.1:5088/graphql` matching `ImportCommand.cs:22`; remote requires `ROOK_GRAPHROOTS_ALLOW_REMOTE=1` + HTTPS; `follow_redirects=False`; zero native headers; checks HTTP 200 GraphQL `"errors"`), `ledger.py`, `offline_adapter.py`, `staleness.py`, `service.py`.
2. **Strangler Fig Registration & Startup Owner:**
   - Schemas in `mcp_server/src/rook/schemas/gh.py` (`GH2_TOOLS`).
   - Literal `@register_handler("gh2_graphroots_snapshot")`, `@register_handler("gh2_graphroots_push")`, `@register_handler("gh2_provenance")` inside immediate child **`mcp_server/src/rook/handlers/gh2_graphroots.py`**, imported by `mcp_server/src/rook/handlers/__init__.py`, which **`server.py` imports explicitly at module startup** (`external_mcp.py:485` static AST discovery).
   - Scoped fresh-process parity gate asserts all 3 Slice 3 names (`{"gh2_graphroots_snapshot", "gh2_graphroots_push", "gh2_provenance"}`) in scoped `collect_wire_dispatch_evidence()` and runtime `dispatch_registry.TOOL_HANDLERS`, and asserts profile advertisement subsets separately (**3** in `full` [`422`], **2** in `readonly` [`143`], **0** in `lean` [`20`]; `461` builtin schemas). (Does not demand global migration of existing switch-dispatched `gh2_*` tools like `gh2_bake`.)
   - `gh2_bake` continues through `_dispatch_gh2_live` in `server.py` with post-call SQLite receipt ingestion & `ack_execution_receipt` / pending-receipt recovery.
3. **Single Mode-Aware Route Resolution & `DispatchContext` Threading (`targeting.py`, `dispatch_registry.py`, `server.py`):**
   - Extend `DispatchContext` (`dispatch_registry.py:26`) with optional `verified_instance: dict[str, Any] | None = None`, populated cleanly by `server.py` along with `port = route.target.port` (guaranteed non-null even when resolved by `session="rhino-<pid>"`!) so every live call & follow-up paged request passes `(port, verified_instance)` explicitly to GH2 preflight.
   - Extend `targeting.resolve_tool_route(name, ..., policy_override=effective_policy, refuse_ambiguous_read=...)` so `targeting.resolve_effective_policy(name, arguments)` runs **once** before `server.py:10952` and is passed directly into that single `resolve_tool_route` call (never reloading the static policy!):
     - **`gh2_graphroots_snapshot` (`readonly`):** Validates **exclusively** one of `path` (`False`, `"read"`, rejects `session`) or `doc_identity` (`True`, `"read"`, **`refuse_ambiguous_read=True`** — two unselected Rhino instances fail with `multiple_rhino_instances`, never silently picking instance 0!).
     - **`gh2_graphroots_push` (`full`):** For export (`action="export"`, default), requires **exclusively** one source among `path`, `snapshot`, `snapshot_path`, `doc_identity` AND at least one explicit target (`output_path` and/or `push_graphql=True` / `graphql_url`, defaulting to `ROOK_GRAPHROOTS_URL` / `http://127.0.0.1:5088/graphql` ONLY when `push_graphql=True`; `push(output_path=...)` alone makes **zero** network calls). Combined pushes return explicit per-destination `{ fileResult, graphqlResult }` so partial success (file written, GraphQL failed) is crystal-clear. Export with `path`, `snapshot`, or `snapshot_path` -> `RhinoToolPolicy(False, "mutate")`; with `doc_identity` -> `RhinoToolPolicy(True, "mutate")`. Supports `action="recover_receipt"` (exempt from export source/destination requirements — accepts `execution_id` or recovers all `<data_dir>/pending-receipts/*.json`; `RhinoToolPolicy(False, "mutate")` unless `recover_live=True`). All 3 path inputs (`path`, `snapshot_path`, `output_path`) pass `rook_gh2_support.containment`.
     - **`gh2_provenance` (`readonly`):**
       - `verify_live=False` -> `RhinoToolPolicy(False, "read")`.
       - `verify_live=True`: resolves route with `policy_override=RhinoToolPolicy(True, "read")`, `refuse_ambiguous_read=True`:
         - If `no_rhino_instance` OR all discovered instances have `rhinoMajorVersion < 9` (sole Rhino 8 host, provided no explicit `session`/`port`/panel lock targeted Rhino 8 specifically!) -> falls back cleanly to offline SQLite + `.ghz` check (`unknown_source_unloaded`, explicit reason `"rhino9_not_running"` / `"rhino9_unavailable_only_rhino8"`).
         - Any ambiguous/conflicting/locked failure (`multiple_rhino_instances`, `stale_target`, `selector_conflict`, `requested_port_not_discovered`, `panel_target_config_error`) **fails loudly** — never silently falling back to offline or wrong process!

---

## 4. Phased Implementation Plan & Verification Gates

- **Phase 3.0 — Empirical `.ghz` & Live SDK Probe (`artifacts/rhino9-gh2/phase_3/` — COMPLETE):** Saved real Rhino 9 `.ghz` definitions ([phase3_topology.ghz](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_topology.ghz), [phase3_shared_clusters.ghz](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/phase3_shared_clusters.ghz)), verified reopen fidelity + carrier/hash-only shared clusters + `CustomValues["__cluster"]` boundary mapping + `GeometryBase.ToJSON` SHA-256 + `rook.provenance.v1` Undo/Redo, fixed `Cluster` `in/i[*]/Nomen | SortKey` -> `"optional"` in `examined-types-table.json`, and documented all findings in [ghz-topology-probe.md](file:///c:/repos/Rook-gh2/artifacts/rhino9-gh2/phase_3/ghz-topology-probe.md).
- **Phase 3.1 — GraphRoots v2 Core, Mode-Aware Routing & Push:** Create shared corpus `gh2/contracts/graphroots-vectors/` (incl. empty flat array `[]`, `NodeType` assembly-without-library rejection, `100,000` pass / `100,001` nested reject, GraphQL variables, UUID5 byte vectors) + validate realistic snapshot through `DbExtensionProperties.ValidateAndFlatten`; implement `Rook.Gh2.GraphRoots`, conditional Rhino 9 `/gh2/graphroots-snapshot` (with `snapshotToken` paging across all 10 arrays and `> 512 KiB` envelope+row fallback/refusal), Python `gh2_graphroots` + `handlers/gh2_graphroots.py` + `targeting.resolve_effective_policy` + `DispatchContext.verified_instance`. Gate: vector parity, scoped Strangler Fig fresh-process check (`3` in `full` / `2` in `readonly` / `0` in `lean`), two-session `multiple_rhino_instances` + panel-lock tests, transport security tests (`follow_redirects=False`, zero native headers, HTTP 200 GraphQL errors), zero-network `output_path` push, combined per-destination failure reporting, single `600 KiB` oversized node fallback, Rhino 8 route invariance (`404` on Rhino 8).
- **Phase 3.2 — Recoverable Bake Receipts, Stamping & Sidecar-Safe SQLite Staleness:** Pre-dispatch `execution_id`, in-flight `Gh2OperationRegistry` reservation, durable completed-ID lookup after restart, durable `pending-receipts/` + `Gh2ExecutionReceiptStore`, paged `fetch_execution_receipt` (`<= 512 KiB` envelope+row) + `ack_execution_receipt`, `aid` in `rook.provenance.v1` with serialized `<= 512` byte enforcement, `output_geometry_sha256`, `BEGIN IMMEDIATE` writer + sidecar-safe `mode=ro&immutable=1` / active-WAL `mode=ro` reader, and `gh2_graphroots_push(action="recover_receipt")`. Gate: in-flight duplicate retry + dropped-response commit with `stamp_provenance=false` + restart retry recovers/preserves exactly 1 bake & 1 SQLite tx, `504` / `413` / single `600 KiB` artifact recovery, `Replace` -> Undo -> Redo freshness, cross-`.3dm` copy via `aid`, forced stamp failure, absent-DB / zero-sidecar clean-DB / active-WAL `readonly` tests, `SQLITE_BUSY` -> `recover_receipt`.
- **Phase 3.3 — Offline `.ghz` Topology Extraction (C# + Python Parity):** `GhzReader.ExtractTopology` + `rook_gh2_reader.extract_topology` + shared-cluster carrier + boundary-port mapping. Gate: canonical byte-identical C#/Python offline outputs AND offline-vs-reopened-live equivalence across **reproducible archive fields** + both-parent shared cluster resolution + `save` vs `save_copy` separation.
- **Phase 3.4 — Live Rhino 9 E2E Qualification, Proposal & Review:** Run `verify_phase_3_e2e.py` covering end-to-end GraphRoots + staleness + sole-Rhino-8 fallback vs multi-Rhino refusal + `readonly` wall direct & `rook_tools_call`; draft `docs/superpowers/specs/graphroots-provenance-proposal.md`; optional live Neo4j gate via `ROOK_GRAPHROOTS_TEST_URL`; bounded Astra implementation review (up to 3 rounds).

---

## 5. Security, Safety & Maintainability Invariants

1. **Outbound HTTP (`graphql_client.py`):** In `_RAW_CLIENT_ALLOWLIST`; loopback-only HTTP by default (`127.0.0.1`, `localhost`, `::1`; remote requires `ROOK_GRAPHROOTS_ALLOW_REMOTE=1` + `https://`), `follow_redirects=False`, zero Rook internal headers, HTTP 200 GraphQL `"errors"` parsed.
2. **Containment (`rook_gh2_support.containment`):** Applied uniformly to `path`, `snapshot_path`, and `output_path` (`trusted-roots.json` + Rook config protection + atomic write).
3. **`readonly` Wall & Sidecar-Free Guarantee:** Direct + `rook_tools_call` denial on `gh2_graphroots_push`; `gh2_graphroots_snapshot` and `gh2_provenance` never open SQLite writable or create `-wal`/`-shm` sidecars on clean DBs or missing DBs.
4. **Native Buffer & Entity Bounds:** All snapshot/receipt pages `<= 512 KiB`; `100,000` dense entity limit; `rook.provenance.v1` finalized UTF-8 size `<= 512` bytes.
5. **Rhino 8 Route & Binary Isolation:** Native `/gh2/graphroots-*` routes gated on `GetRhinoHostMajorVersion() >= 9`; zero touches to Rhino 8 binaries or capabilities.
