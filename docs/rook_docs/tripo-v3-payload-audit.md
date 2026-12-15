# Tripo v3 API Payload & Binary Container Audit (Slice 0)

- **Status:** Steps 0A & 0B live captures complete (`2026-12-14`). Step 0C (live Rhino 8 `_-Import` verification) pending Rhino 8 launch before Slice 4.
- **API Base Origin:** `https://openapi.tripo3d.ai/v3/`
- **Authentication:** `Authorization: Bearer <apiKey>` (HTTP `401` on invalid key: `{"code": 2, "status": "error", "message": "Invalid API key", ...}`)
- **Fixtures Directory:** [`src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures)

All live captures followed [`video-provider-payload-audit.md`](video-provider-payload-audit.md) redaction rules: zero API keys or bearer secret tokens, zero signed query parameters, redacted account identifiers (`tcli_redactedaccount0000000000000000`), normalized synthetic UUIDs, and zero local filesystem paths. Real observed CDN hostnames are preserved for allowlist verification.

---

## 1. Account & Balance Endpoint

- **Request:** `GET /v3/account/balance`
- **Response (`200`):**
  ```json
  {
    "code": 0,
    "status": "success",
    "data": {
      "balance": 1500.0,
      "currency": "USD",
      "frozen": 0.0,
      "balance_amount": "15.00",
      "frozen_amount": "0.00"
    }
  }
  ```
- **Unauthorized (`401`):** `code: 2`, `status: "error"`, `message: "Invalid API key"`.
- **Fixture:** [`account-balance.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/account-balance.json), [`account-balance-unauthorized.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/account-balance-unauthorized.json).

---

## 2. File Upload Endpoint (`POST /v3/files`)

- **Request:** `multipart/form-data` with field name `"file"`, `Accept: application/json`, `Authorization: Bearer <apiKey>`.
- **Response (`200`):**
  ```json
  {
    "code": 0,
    "status": "success",
    "data": {
      "file_token": "file_00000001-0000-4000-8000-000000000001"
    }
  }
  ```
- **Observed Inputs Accepted:** PNG images, JPEG images, WEBP images (server accepted WEBP upload cleanly), and 3D model binaries (`.fbx`, `.glb`) used as source inputs to `/v3/mesh/decimate` and `/v3/models/convert`.
- **Note on Rook policy:** Keep `.webp` source rejection pre-ledger on `"tripo"` in `SupportedSourceExtensions` per Spec §3.4 unless explicitly enabled later, as Tripo generation inputs natively expect `png`/`jpeg` (`file.type: "jpeg"`/`"png"`).
- **Fixture:** [`file-upload.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/file-upload.json).

---

## 3. Verified Model Tags & Quad Support

Zero-credit live validation probes against `/v3/generation/*` and `/v3/mesh/decimate` returned Tripo v3's authoritative server-enforced enum lists (`code: 1004`):

| Category | Model Tag (`model`) | Quad Topology (`quad: true`) | `face_limit` Range (Quad) | Notes |
| --- | --- | --- | --- | --- |
| Generation (Flagship Ultra) | `v3.5-20261108` | **Not supported** | N/A (triangle) | Rejects `quad: true` with `400 code 1004`; follow with `/v3/mesh/decimate` for quads |
| Generation (Flagship Balanced) | `v3.1-20260211` | **Supported** | `<= 150000` (`geometry_quality=standard`) | Returns **GLB** by default, **binary FBX** when `quad=true` |
| Generation (Quad Low-Poly) | `P2-20260801` | **Supported** | `48 .. 25000` | Dedicated clean quad-first topology tier |
| Generation (Low-Poly Tri) | `P1-20260311` | **Not supported** | N/A | Rejects `quad: true`; recommends `P2-20260801` |
| Generation (Legacy v3.0) | `v3.0-20250812` | Available via generation | Legacy | Superseded by `v3.1-20260211` / `v3.5-20261108` |
| Retopology (`/v3/mesh/decimate`) | `v3.0` | **Supported** | `500 .. 10000` | Smart retopology; produces binary FBX (`~95.6%` quad-dominant in sample) |
| Retopology (`/v3/mesh/decimate`) | `v2.0` | **Supported** | `500 .. 10000` | Legacy smart retopology |
| Retopology (`/v3/mesh/decimate`) | `v1.0` | **Supported** | `500 .. 150000` | Basic decimation |

---

## 4. Generation & Post-Processing Wire Schemas

### 4.1 `POST /v3/generation/text-to-model`
- **Request:** `{ "model": "v3.1-20260211", "prompt": "..." }` (plus optional options such as `texture`, `pbr`, `geometry_quality`).
- **Submit Response (`200`):** `{ "code": 0, "status": "success", "data": { "type": "text_to_model", "status": "queued", "task_id": "<uuid>" } }`.
- **Completed `output` keys:** `model_url` (`.glb`), `rendered_image_url` (`.webp`), `generated_image_url` (`.jpeg`).
- **Fixture:** [`task-text-to-model-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-text-to-model-complete.json).

### 4.2 `POST /v3/generation/image-to-model`
- **CRITICAL WIRE FINDING:** `"input"` MUST be a **scalar string** (`"<file_token>"` or URL), **NOT** an object (`{"file_token": "..."}` fails with `400 "file is required for image_to_model"`).
- **Request:** `{ "model": "v3.1-20260211", "input": "<file_token>", "quad": true, "face_limit": 5000 }`.
- **Completed `output` keys (`quad=true`):** `model_url` (`.fbx`), `rendered_image_url` (`.webp`).
- **Fixtures:** [`task-in-progress.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-in-progress.json), [`task-image-to-model-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-image-to-model-complete.json).

### 4.3 `POST /v3/generation/multiview-to-model` (Sparse Views)
- **CRITICAL WIRE FINDING:** Top-level dictionary `inputs: {"front": ...}` is **rejected** (`400 "files or inputs are required"`).
- **Accepted Sparse Wire Encoding:** Array of single-key view objects in allowed key set `[front, left, back, right]`, minimum 2 views (`at least 2 multiview files must be provided`):
  ```json
  {
    "model": "v3.1-20260211",
    "inputs": [
      { "front": "<front_file_token>" },
      { "back": "<back_file_token>" }
    ]
  }
  ```
- Server resolves this into canonical 4-slot `[front, null, back, null]` in `data.input.files`.
- **Fixture:** [`task-multiview-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-multiview-complete.json).

### 4.4 `POST /v3/mesh/decimate` (Quad Retopology)
- **Request:** `{ "input": "<task_id_or_file_token>", "model": "v3.0", "quad": true, "face_limit": 4000 }`.
- **Large Upload Timeout Observation:** Submitting a `45 MB` uploaded `.glb` `file_token` timed out client reads at `60s` while Tripo still billed and processed server-side (`SubmissionDisposition.Unknown`). `TripoApiClient` submit timeout **must be `>= 150s`**, and `SubmissionDisposition.Unknown` **must never** trigger a second paid POST. Submitting a smaller `.fbx` `file_token` (`1.9 MB`) returned `200` within seconds.
- **Completed `output` Keys:** Includes both URL strings (`model_url` `.fbx`, `rendered_image_url` `.webp`) AND non-URL numeric/array fields on `file_token` inputs (`normalize_scale`: float, `normalize_translation`: `[float, float, float]`). `TripoResultMapper` **must** safely ignore non-string entries in `output` (or parse them only as optional numeric metadata) rather than assuming every `output` property is a URL string.
- **Fixtures:** [`task-retopology-from-task-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-retopology-from-task-complete.json), [`task-retopology-from-token-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-retopology-from-token-complete.json).

### 4.5 `POST /v3/models/convert` (Format Conversion)
- **Allowed `format` Enum Values (Server-Enforced):** `3MF`, `FBX`, `GLTF`, `OBJ`, `STL`, `USDZ`.
- **`"GLB"` is REJECTED (`400 code 1004`)!**
  - Catalog option `target_format` exposes `"FBX"`, `"OBJ"`, `"GLB"`, `"STL"`, `"USDZ"`.
  - `TripoReconstructionProvider` MUST map `"GLB"` → wire `"format": "GLTF"`, which Tripo delivers directly as a **raw binary `.glb`** (`b"glTF"`).
- **Retopology Child Eligibility:** Passing a `highpoly_to_lowpoly` retopology child `task_id` directly as `convert` `"input"` **succeeded (`200`)** and produced valid binary quad FBX (`5.0` credits).
- **Fixtures:** [`task-convert-fbx-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-convert-fbx-complete.json), [`task-convert-obj-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-convert-obj-complete.json), [`task-convert-glb-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-convert-glb-complete.json), [`task-convert-stl-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-convert-stl-complete.json), [`task-convert-usdz-complete.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-convert-usdz-complete.json).

---

## 5. Polling, Cancellation & Error Payloads

- **Polling (`GET /v3/tasks/{task_id}`):**
  - Observed non-terminal statuses: `"queued"`, `"running"` (with `progress`: `1..99`).
  - Observed terminal success: `"success"` (`progress: 100`, `credits_consumed`, `cost_amount`, `files_expire_at`, `files_expired`).
  - Unknown/missing task ID returns HTTP `404` `{ "code": 2001, "status": "error", "message": "The task is not found", ... }`.
- **Cancellation Probe (`LocalStopOnlyOutcome`):**
  - `DELETE /v3/tasks/{id}` → HTTP `405` (`code: 1003`, `"HTTP method 'DELETE' is not supported for this endpoint; use GET"`).
  - `POST /v3/tasks/{id}/cancel` → HTTP `404` (`code: 4001`, `"No endpoint found: POST /v3/tasks/.../cancel"`).
  - **Result:** Tripo v3 exposes no remote cancellation endpoint. `TripoReconstructionProvider.CancelAsync` MUST return `ProviderCancelOutcome.LocalStopOnlyOutcome`, which transitions the local ledger entry to `Cancelled` (with `local_stop_only = true`) and stops local polling without misreporting remote server cancellation.
- **Fixture Honesty Notes:**
  - `task-cancelled.json`: **Omitted** because Tripo v3 has no remote cancel endpoint (not fabricated).
  - [`task-failed.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-failed.json): Sanitized live HTTP `400` validation error envelope (`code: 1004`); no async task entered `status: "failed"` during the live matrix.
  - [`task-expired-ineligible.json`](../../src/Rook.Tests/Services/Reconstruction/Tripo/Fixtures/task-expired-ineligible.json): Sanitized live HTTP `404` task-not-found / ineligible error envelope (`code: 2001`).

---

## 6. Pre-Submission Post-Process Source Eligibility Decision Table

| Source Package Type | Server Task Retention Status | Action Before Issuing Paid POST |
| --- | --- | --- |
| Tripo `generation` (`text_to_model`, `image_to_model`, `multiview_to_model`) | Not expired (`!files_expired` & `now < files_expire_at - 10m`) | Pass scalar `"input": "<parent_provider_task_id>"` |
| Tripo `retopology` (`highpoly_to_lowpoly`) child task | Not expired (`!files_expired` & `now < files_expire_at - 10m`) | **Eligible directly** via scalar `"input": "<parent_provider_task_id>"` (verified live on `models/convert`); if expired, fall back to `file_token` below |
| Tripo `convert` child, expired Tripo task (`files_expired` or past `files_expire_at` ~8d window), or `fal`/external package | N/A or expired | Upload local package primary mesh (`model_fbx` / `model_glb` / `model_obj`) via `POST /v3/files` → send scalar `"input": "<file_token>"`. Reject pre-billing (`400 postprocess_source_ineligible`) if no uploadable local mesh exists |
| Any indeterminate HTTP response (`3xx`, timeout, `408`/`>=500`, connection reset) | N/A | Record `SubmissionDisposition.Unknown` (`retryable: false`, `details.job_id`). **Never** issue a second paid POST automatically |

---

## 7. CDN Download Hostnames & Container / Binary Inspection

- **Observed CDN Origin:** `https://openapi-dl.data.tripo3d.com` (port `443`, direct HTTP `200`, `Content-Type: binary/octet-stream`, `0` redirect hops, signed URL query auth).
  - `TripoReconstructionProvider.IsAllowedDownloadUri` must allow `openapi-dl.data.tripo3d.com` (and wildcard-safe subdomains under `*.tripo3d.com` / `*.tripo3d.ai` only via strict HTTPS port-443 host checks).
- **Downloaded Assets & Container Formats:**

| Operation / Format | Wire `format` | CDN URL Extension | Magic Bytes / Container | Size (Sample) | Materializer / Native Import Notes |
| --- | --- | --- | --- | --- | --- |
| `T3D` / `MV3D` default | N/A | `.glb` | `glTF` binary (`b"glTF"`) | ~44–45 MB | Store as `model_glb` |
| `I3D` (`quad=true`) | N/A | `.fbx` | `Kaydara FBX Binary  \0` (`v7400`) | 1.91 MB | `UpAxis=1` (Y-up), `UnitScaleFactor=1.0`, `4,877` quads / `0` tris, embedded PBR |
| `mesh/decimate` (`quad=true`) | N/A | `.fbx` | `Kaydara FBX Binary  \0` (`v7400`) | 0.61–0.79 MB | `quad`-dominant, embedded PBR |
| `models/convert` `FBX` | `"FBX"` | `.fbx` | `Kaydara FBX Binary  \0` (`v7400`) | 0.82 MB | `UpAxis=1` (Y-up), `UnitScaleFactor=100.0`, `3,673` quads / `170` tris, embedded PBR |
| `models/convert` `OBJ` | `"OBJ"` | `.zip` | `PK\x03\x04` (ZIP) | 41.69 MB | Contains `.obj`, `.mtl` (uses `map_Kd`, `map_Ns`, `map_Pr`, `map_refl`, `map_Pm`, `map_Bump -bm 1.000000 ...`), and 4 `.jpg` maps; unpack into package roles + record `provider_file_names` |
| `models/convert` `GLTF` | `"GLTF"` | `.glb` | `glTF` binary (`b"glTF"`) | 43.70 MB | Store as `model_glb` |
| `models/convert` `STL` | `"STL"` | `.stl` | Binary STL (80-byte zero header + `uint32` count) | 74.99 MB | Exact size `84 + 50 * tri_count` (`1,499,766` tris); admit as `model_stl` (export-only) |
| `models/convert` `USDZ` | `"USDZ"` | `.usdz` | `PK\x03\x04` (USDZ ZIP) | 55.37 MB | Contains `scene.usdc` + `textures/*.jpg`; **do NOT unzip**; store intact as `model_usdz` (export-only) |
| Preview Thumbnail | N/A | `.webp` | `RIFF....WEBP` | ~90–112 KB | Store as `preview_image` |
| T3D Concept Image | N/A | `.jpeg` | JPEG (`FFD8FFE0`) | ~90 KB | Store as auxiliary image/reference |

- **CRITICAL Binary FBX Confinement Finding:**
  - Deep node parsing of Tripo `v7400` FBX binaries confirmed **all PBR maps (`BaseColor`, `Metallic`, `Normal`/`Normal_Bake`, `Roughness`) are embedded inside `Objects/Video` nodes as `Content` (`'R'`) byte blobs**.
  - Simultaneously, `Texture/FileName` stores Tripo's Linux build path (`/mnt/pfs/server/<acct>/.../*.fbm/*.jpg`) and `Video/RelativeFilename` stores `<name>.fbm/*.jpg`.
  - **Consequence for Slice 4 (`PrepareImport`):** Binary FBX validation MUST parse binary FBX `Objects/Video` / `Texture` nodes (rather than performing naive ASCII substring scans for `/mnt/` paths): allow embedded textures where `Objects/Video` carries a non-empty `Content` blob (and ignore build-host `FileName` on already-embedded clips), while rejecting unembedded `Video`/`Texture` external paths that escape `import_bundle_{importId:N}`.

---

## 8. Observed Credit Spend Summary

| Step | Endpoint | Credits | USD Equivalent |
| --- | --- | --- | --- |
| Step 0A | `account/balance`, `files`, error/cancel probes | `0.0` | `$0.00` |
| B1 | `POST /v3/generation/text-to-model` (`v3.1-20260211`) | `20.0` | `$0.20` |
| B2 | `POST /v3/generation/image-to-model` (`v3.1-20260211`, `quad=true`) | `35.0` | `$0.35` |
| B3 | `POST /v3/generation/multiview-to-model` (`v3.1-20260211`, 2 views) | `30.0` | `$0.30` |
| B4a | `POST /v3/mesh/decimate` (`v3.0`, `quad=true`, task ID) | `40.0` | `$0.40` |
| B4b | `POST /v3/mesh/decimate` (`v3.0`, 60s timeout billed + clean retry `40 + 40`) | `80.0` | `$0.80` |
| B5 | `POST /v3/models/convert` (`FBX`, `OBJ`, `GLTF`, `STL`, `USDZ` @ 5 each) | `25.0` | `$0.25` |
| **Total** | | **`230.0`** | **`$2.30`** |

---

## 9. Step 0C — Live Rhino 8 `_-Import` FBX Audit

- **Status:** **Complete (2026-12-14 on Rhino 8.39 `rhino-680`, doc units `millimeters`)**
- **Sample Artifact:** Staged outside git as `tripo_quad_sample.fbx` (`818,428` bytes, `Kaydara FBX Binary  \0` v7400, `UpAxis=1`, `UnitScaleFactor=100.0`, `3,673` quads / `170` tris, embedded PBR textures).

### Observed Behavior

1. **Path separator sensitivity & modal dialogs:**
   - Passing forward slashes (`C:/...`) to `_-Import "<path>" _Enter` **silently failed** (`Import produced no objects`).
   - Passing Windows backslashes (`C:\...`) completed immediately with **zero blocking modal dialogs** (`importedCount: 1`, `format: "fbx"`).

2. **Object types, blocks, lights, geometry, orientation & scale:**
   - Imported **1 `Mesh`** object (`tripo_node_20c8e009`, `3,843` faces, `5,072` vertices, `isClosed: true`). `rhino_blocks` count remained `0` and `unlistedByReason` (`hidden`/`layerOff`/`light`) remained `0`/`0`/`0`.
   - Bounding box in millimeters: `min [-446.2891, -499.0235, -442.3828]` to `max [446.2891, 499.0234, 442.3828]` (~`1 m` scale from `UnitScaleFactor=100.0`).
   - Rendered `Top`, `Front`, and `Perspective` captures (plus user visual confirmation) proved **Rhino 8 does NOT auto-rotate FBX `UpAxis=1` (Y-up) to Z-up**: the stool lands upright along World `+Y` (lying on its side on the XY plane). Slice 4's `up_axis_fix` (`+90°` around X) MUST remain enabled by default for Tripo FBX.

3. **FBX texture extraction & PBR channel drop (`step0c_fbx_single.3dm`):**
   - Rhino 8 extracted all 4 embedded FBX `Objects/Video/Content` clips into a sibling **8.3 short-path** `.fbm` directory next to the `.fbx` (`TRIPO_~1.fbm\` containing `tripo_node_1f34efce-5bea-4e14-9334-59c89ba26fc0_BaseColor.jpg` (`284,048` B), `..._Normal_Bake.jpg` (`145,876` B), `tripo_model_roughness.jpg` (`53,737` B), and `tripo_model_metallic.jpg` (`98,187` B)).
   - Inspecting `step0c_fbx_single.3dm` RDK `<material-section>` XML and zlib streams proved Rhino 8 created one PBR `RenderMaterial` (`instance-name="tripo_mat_20c8e009"`) with **ONLY `child-slot-name="pbr-base-color"`** referencing `<filename>...\\TRIPO_~1.fbm\\..._BaseColor.jpg</filename>`, and embedded **only** that single `284,048`-byte `BaseColor` JPEG into `.3dm` (`zlib@831363`).
   - Rhino 8 **dropped `Normal_Bake.jpg`, `tripo_model_roughness.jpg`, and `tripo_model_metallic.jpg`** completely (`pbr-metallic-on`, `pbr-roughness-on`, `pbr-bump-on` all `false`, `pbr-roughness` = `0`, producing an unintended glossy finish), while `MaterialsHandler.cpp` (`mat.TextureBitmap() != nullptr`) reported `hasTexture: false` because it only checks legacy `bitmap_texture`.

4. **Multi-import & same-basename `.3dm` collision proof:**
   - **Unique basenames (`bundle_a\model.fbx` vs `bundle_b\model.fbx`):** Before saving, each bundle extracted into its own `<dir>\model.fbm\`, keeping brown (`tripo_mat_20c8e009`) and cyan (`tripo_mat_bbbbbbbb`) distinct (`rhino_materials` count `2`). Wait: `rhino_material_purge` cleared `m_material_table`, yet stale `<material>` entries lingered in RDK `<material-section>`.
   - **Critical flat unpack on `.3dm` reopen (`step0c_same_basename.3dm`):** When two imported FBX models used distinct material names (`tripo_mat_cccccccc`, `tripo_mat_dddddddd`) and different BaseColor JPEG bytes (`8549da454d19` brown vs `110331f2da58` cyan) inside separate `bundle_c1\` and `bundle_c2\` folders **with the same texture basename** (`same_name2_00000000-0000-0000-0000-000000000000_BaseColor.jpg`), both textures initially rendered distinctly (`Top` capture before save) and both JPEG streams were stored inside `step0c_same_basename.3dm`. After deleting `bundle_c1\`/`bundle_c2\` on disk and reopening `step0c_same_basename.3dm` in Rhino 8, Rhino unpacked embedded textures into a **flat** sibling directory `step0c_same_basename_embedded_files\` keyed solely by filename—producing only **one** `same_name2_..._BaseColor.jpg` (`8549DA454D19` brown)—causing **both stools to render brown**.

### Audit of Current Rook Implementation & Slice 4 Recommendations

1. **Root cause of existing Rook texture conflicts:**
   - `ArtifactStore.cs` (`Create` / `CreateFromFiles`) writes every package's extracted textures using identical role basenames (`texture_base_color.png`, `texture_normal.png`, `texture_roughness.png`, `texture_metallic.png`, `texture.png`) inside `<dayKey>\<packageId>\`.
   - `ReconstructionOpHandler.MaterialRepair` passes those raw role paths directly to native `ApplyReconstructionMaterialRepair` (`ImportExportHandler.cpp`), which binds them via `ON_FileReference::CreateFromFullPath(texturePathW, false, true)`. Even though the full paths differ by `<packageId>`, saving & reopening a `.3dm` (or Rhino embedded-file unpacking) flattens them by basename into `<doc>_embedded_files\`, causing different imported assets' `texture_base_color.png` / `texture_normal.png` / `tripo_model_roughness.jpg` / `tripo_model_metallic.jpg` files to overwrite one another.
   - Separately, `MaterialRepair` runs unconditionally when top-level `texture*` blobs exist, creating a second material (`Rook Reconstruction <importId8>`) and leaving the importer's original material orphaned; meanwhile Tripo FBX has **no** top-level `texture*` blobs, so `MaterialRepair` skips FBX altogether and leaves Tripo FBX missing normal/roughness/metallic maps.

2. **Recommended Fixes to Incorporate in Slice 4 / Native+Prepare Boundary:**
   - **Normalize path separators (`/` → `\`)** on the path passed to `_-Import` in `ImportExportHandler.cpp`.
   - **Guarantee globally unique texture filenames before Rhino sees them:** When staging/preparing textures for `MaterialRepair` (OBJ, GLB, or FBX), emit package/import-unique filenames (e.g., `rook_<pkg8>_<import8>_base_color.<ext>`, never bare `texture_base_color.png` or `tripo_model_roughness.jpg`). For **binary FBX** with embedded `Objects/Video/Content` clips (like Tripo FBX), extract those embedded PBR clips cleanly with unique names so `MaterialRepair` can bind all 4 channels (`BaseColor` sRGB + `Normal` linear + `Roughness` linear + `Metallic` linear) without leaving an incomplete glossy-plastic material, and either replace/purge the importer's incomplete `tripo_mat_*` material or clean up unused pre-repair materials cleanly. Also verify persistence of `MaterialRepair` texture paths (don't point long-lived Rhino materials at files deleted by `CleanupPreparedReconstructionImport`, or ensure Rhino embeds them cleanly while keeping `import_bundle` cleanup safe).
   - **Keep `up_axis_fix` enabled for Tripo FBX** (`+90°` around X so `+Y` maps to `+Z`) alongside `model_glb`/`model_obj`.
   - **Fix `MaterialsHandler.cpp` `hasTexture` detection** (currently checks only legacy `mat.TextureBitmap() != nullptr`) if needed so `rhino_materials` accurately reflects PBR texture maps too.
