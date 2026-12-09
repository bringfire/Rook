# Proposal: Grasshopper 2 (`.ghz`) Schema v2 Mapping & Companion Provenance (`rook.graphroots.provenance/1`)

- **Target Upstream Repositories:** `GraphRootsSpec`, `GraphRootsApi`, `GraphRootsViewer`
- **Reference Implementation:** `Rook-gh2` (`feat/gh2-slice3`, `gh2/graphroots-cs/`, `gh2/reader-cs/`, `gh2/reader-py/`, `gh2/contracts/graphroots-vectors/`)
- **Status:** Draft Proposal for Upstream Review

---

## 1. Purpose & Motivation

GraphRoots Schema v2 models Grasshopper (`Origin = "grasshopper"`) and Dynamo (`Origin = "dynamo"`) graphs using `ImportSnapshot`, `Document`, `Node`, `Port`, `Edge`, `GroupMembership`, `Nest`, `Library`, `LibraryVersion`, `NodeType`, and `UsedBy` nodes/relations. Today, stock `GraphRootsApi` and `GraphRootsViewer` focus on Grasshopper 1 (`.gh` / `.ghx`) archives via `GhxSnapshotBuilder`.

Grasshopper 2 introduces:
1. A new gzipped/tagged-binary/JSON-embedded `.ghz` archive format (`format_version = 2`, distinct `Document.root` / `Requirements.root` entries, hash-only shared cluster instances, `CustomValues["__cluster"]` mediator port bindings, Listen/Shout slots, modifiers, and MetaData).
2. Deterministic execution-to-Rhino-geometry provenance needs when definitions are solved and baked into Rhino documents (`ExecutionRecord`, `BakedArtifactRecord`, Rhino `Undo`/copy/delete tracking, and staleness detection).

This proposal specifies:
1. **GH2 -> GraphRoots Schema v2 Interchange Conventions** that work with **stock unmodified `GraphRootsApi` Schema v2** today (`ImportSnapshotValidator` + `DbExtensionProperties` + `GraphQlSnapshotEncoder`).
2. **A Companion Provenance Contract (`rook.graphroots.provenance/1`)** and **bounded Rhino attribute pointer (`rook.provenance.v1`)** for execution/bake lineage, together with an optional additive GraphQL SDL evolution path for `GraphRootsSpec` / `GraphRootsApi`.

---

## 2. GH2 `.ghz` -> GraphRoots Schema v2 Conventions

### 2.1 Wire & Core Property Compatibility

All exported GH2 snapshots strictly follow `GraphRoots` Schema v2:
- **Portable JSON envelope:** Always emits all 10 top-level arrays (`documents`, `nodes`, `ports`, `edges`, `groupMemberships`, `nests`, `libraries`, `libraryVersions`, `nodeTypes`, `usedBy`).
- **Core enums (JSON vs GraphQL):**
  - Portable JSON: `origin = "grasshopper"`, `kind in {Operator, Parameter, Group, Annotation, Cluster}`, `direction in {In, Out, Both}`.
  - GraphQL `ImportSnapshotInput`: `ORIGIN = GRASSHOPPER`, `KIND = OPERATOR | PARAMETER | GROUP | ANNOTATION | CLUSTER`, `DIRECTION = IN | OUT | BOTH`, and `extensions` encoded via `ExtensionPredicateInput` (`[{ "key": ..., "equals": ... }]`) with top-level `null` values omitted.
- **Dense graph bound:** Total `nodes.length + ports.length + edges.length <= 100,000` (counted across the root and all nested cluster documents).
- **`NodeType` -> `LibraryVersion` FK invariant:** Whenever a `NodeType` carries any non-blank `libraryId`, `version`, or `assemblyVersion`, both `libraryId` and `version` MUST be non-blank and resolve to an existing `(origin, libraryId, version, assemblyVersion ?? "")` row in `libraryVersions`. Built-in GH2 primitives map to core libraries from `Requirements.root` (e.g. `Grasshopper` `00000000-390c-4df5-8778-eca7227dc7cb`).
- **Group memberships:** Every `GroupObject` maps to a `Node` with `kind = "Group"` (`typeId = "00000000-a510-4750-84a8-2494cf1a3b17"`), plus `GroupMembership` tuples `(versionId, memberNodeId, groupNodeId)`.

### 2.2 Content-Addressed `VersionId` & Shared Cluster Identity

Both exporters use RFC 4122 SHA-1 UUIDv5 (`GraphRoots.GraphDb.Uuid5`):

1. **Root `Document.VersionId` (`ns = 65ba840b-4fc0-4ec0-86d4-cf9226b23895`):**
   - **`"file_bytes"` basis:** Computed as `Uuid5(DocumentVersionNamespace, rawGhzBytes)` when opening or saving a `.ghz` archive, yielding byte-identical root `VersionId` across offline readers and live hosts. `save_copy` computes and reports `savedCopyVersionId` for the copy without overwriting the live session's open file basis.
   - **`"canonical_live_graph"` basis:** Used when the live graph has unsaved edits (or when no canonical `.ghz` byte image applies). Serializes sorted nodes (coordinates, `locked`, `hidden`, cluster version ID, script source/language, panel/group settings), sorted ports (access, modifiers, persistent/ref digests), sorted edges (`wireOrder`), sorted group memberships, and sorted library versions with invariant float formatting.
2. **Nested & Shared Cluster `VersionId` (`ns = e375a37e-75cd-4384-9506-ba3ff670a199`):**
   - Offline `.ghz` stores an `InnerDocument` on the carrier `Cluster` instance and only an `InnerDocumentHash` (`Guid128`) on shared hash-only instances.
   - Live GH2 hosts clone `InnerDocument` per instance upon save/reopen (giving distinct `InnerDocument.Identity` GUIDs) while maintaining entanglement and identical inner object structure.
   - Therefore, shared nested documents are content-addressed canonically over inner `(inner_hash, objects, wires)` (never `InnerDocument.Identity`) using `ClusterVersionNamespace`. Duplicate nested child documents are deduplicated into a single nested `Document` row, every referencing parent `Cluster` node emits `gh.clusterVersionId`, and `(parentDocumentId, parentVersionId, childDocumentId, childVersionId)` edges in `nests` are deduplicated.
   - Boundary wires cross between parent `Cluster` `Port`s and inner `Listen` (`ClusterBoundary=1`) / `Shout` (`ClusterBoundary=2`) mediators via `CustomValues["__cluster"]` (`Typ=11` `Guid128`), recorded in `gh.clusterParamMap` (`outerPortGuid=innerMediatorGuid;...`) and `gh.clusterSourcePortId` / `gh.clusterTargetPortId` on edges.

### 2.3 `DbExtensionProperties`-Compliant `gh.*` and `gh2.*` Keys

All GH2 extensions satisfy `^[a-z][a-z0-9]*\.[A-Za-z0-9][A-Za-z0-9._-]*$`, contain only scalar values or 1-D scalar arrays (including `[]`, with zero `null` array elements or nested objects/arrays), and avoid core property collisions (`gh2.extractionSource` instead of `gh2.source`):

| Prefix / Key | Entity | Type | Purpose |
|---|---|---|---|
| `gh.clusterVersionId` | `Node` (`Cluster`) | `string` (UUID) | Content-addressed child `Document.versionId` (retained even when extensions are stripped) |
| `gh.clusterParamMap` | `Node` (`Cluster`) | `string` | Semicolon-delimited `outerPortGuid=innerMediatorGuid` pairs |
| `gh.clusterSourcePortId` / `gh.clusterTargetPortId` | `Edge` | `string` (UUID) | Cross-boundary source/target port IDs for boundary-crossing edges |
| `gh2.majorVersion` | `Document` | `number` (`2`) | Identifies Grasshopper 2 graph schema semantics |
| `gh2.extractionSource` | `Document` | `string` | `"live_rhino9"` or `"offline_ghz"` |
| `gh2.versionBasis` | `Document` | `string` | `"file_bytes"` or `"canonical_live_graph"` |
| `gh2.fileSha256` | `Document` | `string` | SHA-256 hex digest of underlying `.ghz` archive bytes (when applicable) |
| `gh2.formatVersion` | `Document` | `number` | `.ghz` container format version (`2` offline) |
| `gh2.hidden` | `Node` / `Port` | `bool` | Archive `Display == 0` visibility state |
| `gh2.modifiersJson` | `Node` / `Port` | `string` | Compact JSON of Simplify/Graft/Flatten/Reverse/Expression/Principal/Optional modifiers |
| `gh2.rhinoReferenceIds` | `Node` (`Parameter`) | `string[]` | Referenced Rhino object GUIDs (may be empty `[]`) |
| `gh2.persistentDataJson` | `Node` / `Port` | `string` | Compact summary of persistent data tree values |
| `gh2.sliderConfigJson` / `gh2.panelText` / `gh2.toggleValue` / `gh2.colourHex` | `Node` (`Parameter`) | scalar | Parameter-specific configuration |
| `gh2.listenSlotsJson` / `gh2.shoutConfigJson` / `gh2.dataFileConfigJson` / `gh2.scriptSignatureJson` | `Node` | `string` | GH2-specific slot/script metadata |
| `gh2.typeHint` | `Port` | `string` | Port data-type hint (for example script parameter type hint) |
| `gh2.wireOrder` | `Edge` | `number` | 0-based wire order for multi-wire targets |
| `gh2.groupColour` / `gh2.groupBorder` | `Node` (`Group`) | `string` | Group visual metadata |

### 2.4 Clean-Room Offline `.ghz` Topology Interchange (`rook.gh2.topology/1`)

Because GH2 binaries use `.ghz` (`version` header + zlib/LZ-compressed `Document.root` and `Requirements.root` chunks) rather than `.ghx` XML, an upstreamable C# and Python extractor pair emits an identical RFC 8785 canonical JSON document (`rook.gh2.topology/1`) directly from `.ghz` bytes without Rhino installed:
- Extracts manifest requirements (`plugins[]`), nested documents (`documents[]`), objects (`Id`, `TypeId`, `Kind`, `Activity == 0 -> locked`, `Display == 0 -> hidden`, coordinates, `CustomValues["__cluster"]`), parameters (`Access` enum `0 -> "item"`, `1 -> "list"`, `2 -> "tree"`, modifiers, Rhino references), scripts (`source`, `language`, signature), Listen/Shout/Group/Widget payloads, and ordered wires.
- **Honesty rule:** Offline extraction records only data actually present in the `.ghz` archive and never fabricates runtime-only catalogue names or solved outputs.

---

## 3. Companion Provenance Model (`rook.graphroots.provenance/1`)

### 3.1 Conceptual Records (`ExecutionRecord` & `BakedArtifactRecord`)

A GH2 bake links a graph version `(docId, versionId)` and its solved inputs to zero or more output Rhino geometry objects:

- **`ExecutionRecord`:**
  - `executionId` (UUIDv4 assigned **before** dispatch for idempotent retry & crash/timeout recovery)
  - `operationId`, `gh2DocIdentity`, `versionId`, `versionBasis` (`"file_bytes"` | `"canonical_live_graph"`), `extractionSource` (`"live_rhino9"`)
  - `sourceFilePath`, `sourceFileSha256` (when file-backed)
  - `epoch`, `solveGeneration`, `solveId`, `solveState`
  - `rhinoDocSerial`, `rhinoUndoSerial`
  - `bakeKey`, `updateMode` (`"replace"` | `"append"`), `layer`, `name`, `stampProvenance`
  - `inputsDigestSha256` (full digest over inputs, modifiers, and referenced Rhino object geometries)
  - `inputs[]` (`nodeId`, `kind`, `name`, `nickName`, `digestSha256`, `summaryJson`)
  - `rhinoRefs[]` (`paramId`, `nodeId`, `rhinoObjectGuid`, `existsInActiveDoc`, `objectType`, `geometrySha256`)
  - `deletedRhinoGuids[]` (objects removed by `replace` bake)
  - `createdUtc`, `warnings[]`, `stampWarnings[]`

- **`BakedArtifactRecord`:**
  - `artifactId` (`aid` = `Uuid5(ArtifactIdNamespace, $"{executionId:D}:{rhinoObjectGuid:D}")`, `ns = a4f78b56-4d87-4d6d-9b72-52d4f63b1e44`)
  - `executionId`, `rhinoObjectGuid`, `sourceObjectId`, `sourceParamId`, `bakeKey`
  - Nullable data-tree addressing: `treePath` (`"{0;1}"`), `leafIndex` (`0..N`)
  - `layer`, `name`, `geometryType`, `outputGeometrySha256` (deterministic `GeometryBase.ToJSON` SHA-256)
  - `stampedUserString` (`bool`), `stampError`, `stampUtf8Bytes`
  - Supersession fields scoped by `(rhinoDocSerial, gh2DocIdentity, sourceParamId, bakeKey)`: `supersededByExecutionId`, `deletedByExecutionId`
  - Reserved cross-ecosystem link array: `externalArtifactRefs[]` (initially `[]`)

### 3.2 Bounded Rhino UserString Pointer (`rook.provenance.v1`)

Every baked Rhino object receives a compact JSON attribute under UserString key `rook.provenance.v1` **strictly bounded to `<= 512` serialized UTF-8 bytes** (preserving native GH2 `BakeKey` user data and honoring Rhino `Undo`):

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

Truncation ladder when the escaped UTF-8 payload exceeds 512 bytes:
1. Drop `bk` (`bakeKey`)
2. Drop `path` and `idx`
3. Fall back to the canonical ~215-byte pointer `{ "v": 1, "doc", "ver", "exec", "aid" }`

Because full metadata (`bakeKey`, `treePath`, `leafIndex`, `outputGeometrySha256`, `inputsDigestSha256`) lives in the SQLite provenance ledger keyed by `aid`, object lookups survive copy/paste (`userstring_copy` when live GUID != recorded `rhinoObjectGuid`), cross-document transfer (`unknown_ledger_missing` still exposes the stamped pointer), and long `bakeKey` / deep tree paths without bloating `.3dm` attributes.

### 3.3 Staleness, `Replace`, and Rhino `Undo` Semantics

Staleness evaluation classifies an object into:
- `"fresh"`: object exists in Rhino, `outputGeometrySha256` matches, and live GH2 graph `versionId`, `inputsDigestSha256`, and referenced Rhino object geometries all match `ExecutionRecord`.
- `"stale"`: one or more of `object_deleted_in_rhino`, `superseded_by_rebake`, `output_geometry_modified`, `gh2_graph_version_changed`, `gh2_inputs_changed`, `rhino_ref_deleted`, or `rhino_ref_modified`.
- `"unknown_source_unloaded"`: source `.ghz` is not loaded in Rhino 9 or Rhino 9 is unavailable; `fileMatches` strictly hashes `sourceFilePath` vs `sourceFileSha256` (`true` / `false` / `null`) and reports `live_inputs_unverified` rather than guessing `"fresh"`.
- `"unknown_ledger_missing"` / `"unknown_not_tracked"`: object lacks ledger backing (preserving parsed `rook.provenance.v1` pointer when present).

Crucial `Undo` invariant: `supersededByExecutionId` in the ledger records historical replacement, **not** unconditional staleness of the physical Rhino object. If the user runs Rhino `Undo` after a `replace` bake so the original `g1` reappears in RhinoDoc while no newer active bake holds its `bakeKey`, `g1` is evaluated honestly against its own `ExecutionRecord` (reporting `"fresh"` alongside `"supersededInLedger": true` if inputs/geometry match, or `"stale"` if inputs/geometry diverged).

---

## 4. Upstream Adoption Path (`GraphRootsSpec`, `GraphRootsApi`, `GraphRootsViewer`)

1. **Immediate Zero-Breaking Compatibility (Schema v2 Today):**
   - `Rook.Gh2.GraphRoots` (`ImportSnapshot` models, `Uuid5`, `ImportSnapshotValidator`, `GraphQlSnapshotEncoder`, `Gh2TopologySnapshotMapper`) outputs Schema v2 snapshots that validate cleanly against stock `GraphRootsApi` (`ImportSnapshotValidator` + `DbExtensionProperties` + `GraphQlSnapshotEncoder`).
   - An upstream PR to `GraphRootsApi` can adopt `Rook.Gh2.Reader` + `Gh2TopologySnapshotMapper` (or ingest `rook.gh2.topology/1`) as a sibling to `GhxSnapshotBuilder` with no schema migration required.
2. **Optional Future SDL Extension (`GraphRootsSpec` v2.x):**
   Should `GraphRootsApi` store execution & geometry lineage directly in Neo4j alongside the definition graph, the companion model maps cleanly onto two additive node labels and relationships without touching existing `Document` / `Node` / `Port` constraints:

```graphql
type Execution {
  executionId: UUID!
  docId: String!
  versionId: UUID!
  versionBasis: String!
  inputsDigestSha256: String!
  rhinoDocSerial: Int!
  bakeKey: String
  createdUtc: DateTime!
}

type BakedArtifact {
  artifactId: UUID!
  rhinoObjectGuid: UUID!
  outputGeometrySha256: String
  treePath: String
  leafIndex: Int
  bakeKey: String
  supersededByExecutionId: UUID
}

# Relationships:
# (Execution)-[:EXECUTED_VERSION]->(Document)
# (BakedArtifact)-[:PRODUCED_BY]->(Execution)
# (BakedArtifact)-[:PRODUCED_FROM_PORT]->(Port)
# (BakedArtifact)-[:USED_RHINO_REF]->(Document|Node)
```
