"""Rhino render capture, vision artifacts, 2D-to-3D, image, and video tool schemas."""

from __future__ import annotations

from mcp.types import Tool


VISION_CAPTURE_AND_3D_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rhino_render_view",
        description=(
            "Legacy synchronous shortcut to generate a styled image ONLY with "
            "the older sync Nano Banana models ('nano-banana-2' default / 'nano-banana-pro', "
            "or built-in sync fal equivalents 'fal-ai/nano-banana-2', 'fal-ai/nano-banana-pro'). "
            "Does NOT support flagship Nano Banana 3 ('nano-banana-3' / 'gemini-nano-banana-3' fails "
            "with image_job_required). For flagship Nano Banana 3 (1K–8K, thinking_level), "
            "layer decomposition, prompt-only sync models (FLUX Schnell), or other registered models "
            "(GPT Image 2.6, FLUX 2, GPT Image 2 Edit), use rhino_vision_import_image + rhino_image_models + "
            "rhino_image_estimate + rhino_generate_image. "
            "Prompt limit 16 KB. Inline Nano Banana accepts 15 MiB total. Explicit fal Nano Banana 2 and Pro accept 30 MiB per image and 64 MiB total."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "prompt": {"type": "string", "description": "Generation prompt (max 16 KB)."},
                "input_image_path": {"type": "string", "description": "Absolute path to the primary input image (PNG/JPEG/WebP, size limit depends on model)."},
                "reference_image_paths": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Optional reference images (max 8, combined size includes the primary image).",
                },
                "model": {"type": "string", "description": "Legacy sync model id or short alias ONLY ('nano-banana-2' default, 'nano-banana-pro', 'fal-ai/nano-banana-2', 'fal-ai/nano-banana-pro'). Use rhino_generate_image for 'nano-banana-3'."},
                "resolution": {"type": "string", "description": "Output resolution: '1K', '2K', or '4K' (default '1K')."},
                "aspect_ratio": {"type": "string", "description": "Output aspect ratio, e.g. '1:1', '16:9' (default '1:1')."},
                "port": {"type": "integer", "description": "Specific Rhino port to target (multi-instance support)."},
            },
            "required": ["prompt", "input_image_path"],
        },
    ),
    Tool(
        name="rhino_enhance_prompt",
        description=(
            "Expand a short user prompt into a richer structured prompt "
            "via a text-only Gemini call. Stores the result as an "
            "enhanced_prompt artifact. Useful as a preprocessing step "
            "before rhino_render_view when the user's prompt is terse. "
            "Requires the same Gemini API key configuration as "
            "rhino_render_view. Prompt limit 16 KB; optional context "
            "limit 4 KB."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "prompt": {"type": "string", "description": "Original prompt to enhance (max 16 KB)."},
                "context": {"type": "string", "description": "Optional context about the Rhino scene, style target, etc. (max 4 KB)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["prompt"],
        },
    ),
    Tool(
        name="rhino_capture_depth",
        description=(
            "Capture a metric Z-buffer depth map using Rhino's native CRhinoZBuffer "
            "on a detached viewport without modifying the user's docked viewport, falling back "
            "to managed grayscale viewport capture unless require_zbuffer=true or camera is provided. "
            "Pass BOTH width and height (plus optional view) to match rhino_viewport output resolution "
            "and aspect ratio without resizing Rhino's window, or pass camera with explicit width/height "
            "to lock to an exact detached camera frustum. Stores a depth_map artifact and returns "
            "artifact_id + file_path. No API key required — capture is local."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "width": {
                    "type": "integer",
                    "minimum": 100,
                    "maximum": 4000,
                    "description": "Explicit detached output width in pixels (100 <= width <= 4000). BOTH width and height must be provided together (supplying only one is ignored without camera); required when camera is provided.",
                },
                "height": {
                    "type": "integer",
                    "minimum": 100,
                    "maximum": 4000,
                    "description": "Explicit detached output height in pixels (100 <= height <= 4000). BOTH width and height must be provided together (supplying only one is ignored without camera); required when camera is provided.",
                },
                "view": {
                    "type": "string",
                    "description": "Optional standard view ('Top', 'Bottom', 'Front', 'Back', 'Left', 'Right', 'Perspective') or saved named view name. Ignored when camera is provided.",
                },
                "view_id": {
                    "type": "string",
                    "description": "Optional Rhino viewport/layout detail UUID or numeric Rhino view runtime serial number to target explicitly.",
                },
                "invert": {
                    "type": "boolean",
                    "default": True,
                    "description": "Depth polarity: true = near-white / far-black (default), false = near-black / far-white. Ignored by managed grayscale fallback.",
                },
                "require_zbuffer": {
                    "type": "boolean",
                    "default": False,
                    "description": "Require native CRhinoZBuffer metric depth and fail instead of falling back to managed grayscale viewport capture (automatically enforced when camera is provided; default false).",
                },
                "camera": {
                    "type": "object",
                    "description": "Optional explicit detached camera specification; overrides view, enforces require_zbuffer=true, and requires explicit width and height in [100, 4000].",
                    "properties": {
                        "projection": {
                            "type": "string",
                            "enum": ["perspective", "two_point", "parallel"],
                            "description": "Camera projection type.",
                        },
                        "location": {
                            "type": "array",
                            "items": {"type": "number"},
                            "minItems": 3,
                            "maxItems": 3,
                            "description": "Camera eye location [x, y, z].",
                        },
                        "direction": {
                            "type": "array",
                            "items": {"type": "number"},
                            "minItems": 3,
                            "maxItems": 3,
                            "description": "Normalized forward view direction [dx, dy, dz].",
                        },
                        "up": {
                            "type": "array",
                            "items": {"type": "number"},
                            "minItems": 3,
                            "maxItems": 3,
                            "description": "Normalized camera up vector [ux, uy, uz].",
                        },
                        "frustum": {
                            "type": "array",
                            "items": {"type": "number"},
                            "minItems": 6,
                            "maxItems": 6,
                            "description": "Camera frustum bounds [left, right, bottom, top, near, far].",
                        },
                        "axial_target_distance": {
                            "type": "number",
                            "description": "Positive finite axial distance from camera location to target plane.",
                        },
                        "lens_mm": {
                            "type": "number",
                            "description": "Positive finite focal length in millimeters (e.g. 50.0).",
                        },
                    },
                    "required": ["projection", "location", "direction", "up", "frustum", "axial_target_distance", "lens_mm"],
                },
                "max_edge": {
                    "type": "integer",
                    "minimum": 100,
                    "maximum": 4096,
                    "default": 1024,
                    "description": "Maximum edge length in pixels when explicit width/height are omitted (100 <= n <= 4096, default 1024).",
                },
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_vision_artifacts",
        description=(
            "List stored vision artifacts. Returns compact summaries "
            "(artifact_id, kind, created_at, files, parent_ids, flags) "
            "— metadata and absolute file_path are omitted to keep "
            "responses under the bridge buffer. Call "
            "rhino_vision_get_artifact with an id for full detail. "
            "Filters: kind (exact match), approved (bool), limit "
            "(default 100, max 500). Response includes applied_limit "
            "for truncation detection."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "kind": {"type": "string", "description": "Exact-match artifact kind filter (e.g. 'generated_image', 'depth_map', 'enhanced_prompt')."},
                "approved": {"type": "boolean", "description": "Filter by approval state (flags.approved)."},
                "limit": {"type": "integer", "description": "Max results to return (default 100, max 500)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_vision_get_artifact",
        description=(
            "Fetch the full envelope for one vision artifact. Returns "
            "artifact_id, kind, created_at, file_path (absolute), "
            "files, parent_ids, metadata, and flags. No inline image "
            "bytes — callers read the file at file_path directly. "
            "Missing id returns an error envelope with "
            "'Artifact ... not found.'"
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "artifact_id": {"type": "string", "description": "Canonical GUID of the artifact."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["artifact_id"],
        },
    ),
    Tool(
        name="rhino_vision_approve",
        description=(
            "Mark a vision artifact as approved by flipping "
            "flags.approved = true. Idempotent — re-approving is a "
            "no-op-shaped success. Closes the human-approval step "
            "of the human <-> agent handoff: a user approves an "
            "artifact here, and the agent's subsequent "
            "rhino_vision_consume_approved call picks it up. No "
            "disapprove/unset affordance in v1; delete the artifact "
            "if approval needs to be withdrawn."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "artifact_id": {"type": "string", "description": "Canonical GUID of the artifact to approve."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["artifact_id"],
        },
    ),
    Tool(
        name="rhino_vision_delete_artifact",
        description=(
            "Hard-delete a vision artifact (directory + blobs + "
            "manifest). Orphaned parent_ids on other artifacts are "
            "tolerated — lineage is best-effort history, not "
            "referential integrity. Missing id returns an error "
            "envelope; double-delete fails the same way."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "artifact_id": {"type": "string", "description": "Canonical GUID of the artifact to delete."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["artifact_id"],
        },
    ),
    Tool(
        name="rhino_vision_consume_approved",
        description=(
            "Return the most recently-created approved artifact, or "
            "{artifact: null} if none match. Default filter: "
            "kind='generated_image' and flags.approved=true — the "
            "2D->3D handoff consumes a concept image, not a depth "
            "map or prompt. Overridable via 'kind'. Optional 'since' "
            "is an ISO 8601 datetime with explicit offset (Z or "
            "+/-HH:MM) — offset-less strings are rejected, matching "
            "the store's manifest invariant. Scope is GLOBAL in v1 "
            "(the manifest schema does not yet carry "
            "document/session context)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "kind": {"type": "string", "description": "Override the default kind filter (default 'generated_image')."},
                "since": {"type": "string", "description": "ISO 8601 datetime with explicit offset; only artifacts created at or after this point are considered."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_vision_import_image",
        description=(
            "Import a local image file (PNG, JPEG, WebP, or GIF, <= 30 MiB) "
            "into the Vision artifact store with kind='imported_image' and "
            "blob role='image'. Returns artifact_id and stored file_path so "
            "batch scripts and agents can pass local images via media "
            "artifact references to rhino_image_estimate, rhino_generate_image, "
            "rhino_render_video, and rhino_2d_to_3d_submit."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "file_path": {"type": "string", "description": "Absolute path to a local PNG, JPEG, WebP, or GIF file (<= 30 MiB)."},
                "label": {"type": "string", "description": "Optional short label stored in artifact metadata (max 256 chars)."},
                "note": {"type": "string", "description": "Optional note stored in artifact metadata (max 2000 chars)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["file_path"],
        },
    ),
    Tool(
        name="rhino_vision_presentation",
        description=(
            "Dump or schedule-repair WebView panel presentation state "
            "(dark-panel diagnostics); repair returns scheduled:<n> — "
            "dump again to see outcomes."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "action": {"type": "string", "enum": ["dump", "repair"], "description": "'dump' returns per-surface presentation diagnostics; 'repair' schedules an async forced repair on every live web surface."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["action"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_models",
        description=(
            "List curated Rook Reconstruction 2D-to-3D models. "
            "Returns shipped/enabled models by default; pass "
            "include_experimental or include_hidden only when explicitly "
            "debugging catalog entries."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "include_experimental": {"type": "boolean", "description": "Include experimental catalog entries."},
                "include_hidden": {"type": "boolean", "description": "Include hidden catalog entries for debug/dev use."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_submit",
        description=(
            "Submit a Rook Reconstruction 2D-to-3D or Text-to-3D job across "
            "configured providers (fal, tripo). Supports T3D (prompt), I3D "
            "(source_artifact_id), and MV3D (views). Image modes are "
            "artifact-only: provide artifact IDs, not local paths."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "source_artifact_id": {"type": "string", "description": "Primary/front source image artifact id. Required for image-to-3D and multi-view-to-3D modes (even when views[] is also supplied); omit for text-to-3D."},
                "source_role": {"type": "string", "description": "Source artifact file role (default image)."},
                "prompt": {"type": "string", "description": "Text prompt (required for text-to-3D / T3D models; optional guidance for image-to-3D models where prompt.supported=true)."},
                "views": {
                    "type": "array",
                    "description": "Optional multi-view slot bindings [{slot, artifact_id, role?}] matching the selected model's input.view_slots returned by rhino_2d_to_3d_models (e.g. front/back/left/right for Tripo, plus top/bottom/left_front/right_front on fal Hunyuan Pro). Keep front in source_artifact_id too.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "slot": {"type": "string"},
                            "artifact_id": {"type": "string"},
                            "role": {"type": "string"},
                        },
                        "required": ["slot", "artifact_id"],
                    },
                },
                "model_id": {"type": "string", "description": "Full provider model id (fal or tripo) returned by rhino_2d_to_3d_models. Required; no implicit default."},
                "preprocessing_chain": {
                    "type": "array",
                    "maxItems": 0,
                    "items": {"type": "object"},
                    "description": "Reserved manual preprocessing chain; currently must be omitted or empty [].",
                },
                "options": {"type": "object", "description": "Model options declared by rhino_2d_to_3d_models (e.g. quad, face_limit, geometry_quality, texture_quality, generate_type, enable_pbr, face_count)."},
                "estimate_requested": {"type": "boolean", "description": "Request advisory pricing metadata when available."},
                "allow_experimental_model": {"type": "boolean", "description": "Dev/test override: allow submitting an experimental catalog model. Honored only with an explicit model_id; never affects default model resolution. Omit for normal use."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["model_id"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_remove_background",
        description=(
            "Submit an explicit Rook Reconstruction background-removal job "
            "from an existing image artifact. Produces a derived "
            "preprocessed_image artifact linked to its source; the source is "
            "never modified. The contract is artifact-only: provide "
            "source_artifact_id, not a local path."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "source_artifact_id": {"type": "string", "description": "Source image artifact id."},
                "source_role": {"type": "string", "description": "Source artifact file role (default image)."},
                "model_id": {"type": "string", "description": "Optional background-removal model id; defaults to the first enabled remove_background model when omitted."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["source_artifact_id"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_assemble_view_set",
        description=(
            "Assemble a reconstruction_view_set artifact from existing image "
            "artifacts (captured viewports, imported/generated images, or "
            "background-removed images). Synchronous artifact transform: no "
            "provider job, no polling. Copies each view into a view_<slot> file "
            "role, links parent_ids to the sources (never modified), and records "
            "slots_expected/slots_present/complete. Slots: front, left, right, "
            "back, top, three_quarter."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "views": {
                    "type": "array",
                    "description": "Slot bindings. Each: {slot, artifact_id, role?, provenance?}.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "slot": {"type": "string", "description": "One of front,left,right,back,top,three_quarter."},
                            "artifact_id": {"type": "string", "description": "Source image artifact id."},
                            "role": {"type": "string", "description": "Source file role (default image)."},
                            "provenance": {"type": "object", "description": "Optional free-form provenance object stored verbatim."},
                        },
                        "required": ["slot", "artifact_id"],
                    },
                },
                "slots_expected": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Optional expected slots for completeness. Omitted defaults to front,left,right,back. Must not be empty.",
                },
                "method": {"type": "string", "description": "Optional assembly method label (default manual_assembly)."},
                "note": {"type": "string", "description": "Optional free-form note."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["views"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_jobs",
        description="List durable Rook Reconstruction 2D-to-3D jobs. Default limit is managed server-defined.",
        inputSchema={
            "type": "object",
            "properties": {
                "limit": {"type": "integer", "description": "Optional max jobs to return."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_status",
        description="Get status for one Rook Reconstruction 2D-to-3D job.",
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Reconstruction job id."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_cancel",
        description="Best-effort cancel for a queued or active Rook Reconstruction 2D-to-3D job.",
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Reconstruction job id."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_result",
        description="Get the terminal result/package summary for one Rook Reconstruction 2D-to-3D job.",
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Reconstruction job id."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_import",
        description=(
            "Import a reconstruction_package through the reconstruction-owned "
            "native route. Wraps package asset selection, smart SubD/mesh "
            "normalization and grounding, Rhino import, object user-text "
            "association, import-history recording, and provenance repair."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "package_id": {"type": "string", "description": "Reconstruction package artifact id."},
                "targetLayer": {"type": "string", "description": "Optional target layer for imported objects."},
                "assetRole": {"type": "string", "description": "Optional asset role override for debugging/agent use."},
                "import_mode": {"type": "string", "enum": ["mesh", "subd"], "description": "Optional geometry import mode (subd converts quad meshes to Rhino SubD)."},
                "target_size": {"type": "number", "description": "Optional positive target size in active document units."},
                "size_axis": {"type": "string", "enum": ["height", "max_dimension"], "description": "Optional axis measured for target_size scaling."},
                "up_axis_fix": {"type": "string", "enum": ["none", "y_to_z"], "description": "Optional up-axis orientation correction."},
                "grounding": {"type": "string", "enum": ["none", "world_z0", "cplane"], "description": "Optional base grounding mode after scaling."},
                "import_id": {"type": "string", "description": "Optional import receipt id for provenance repair."},
                "repair_imported_ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Optional Rhino object GUIDs from an indeterminate or partial import to repair provenance and history (requires import_id).",
                },
                "asset_role": {"type": "string", "description": "Optional receipt asset_role replayed during provenance/history repair."},
                "import_mode_applied": {"type": "string", "enum": ["mesh", "subd", "mixed"], "description": "Optional receipt import_mode_applied replayed during provenance/history repair."},
                "job_id": {"type": "string", "description": "Optional receipt job_id replayed during provenance/history repair."},
                "path": {"type": "string", "description": "Optional staged asset path replayed during provenance/history repair."},
                "source_path": {"type": "string", "description": "Optional original package blob path replayed during provenance/history repair."},
                "applied_transform": {"type": "object", "description": "Optional applied transform metadata replayed during provenance/history repair."},
                "warnings": {
                    "type": "array",
                    "items": {
                        "oneOf": [
                            {"type": "string"},
                            {"type": "object"},
                        ]
                    },
                    "description": "Optional import warning entries (string codes or structured objects) replayed during provenance/history repair.",
                },
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["package_id"],
        },
    ),
    Tool(
        name="rhino_2d_to_3d_postprocess",
        description=(
            "Submit a post-processing job (retopology or format conversion) "
            "derived from an existing completed reconstruction_package artifact."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "source_package_id": {"type": "string", "description": "Source reconstruction_package artifact id."},
                "operation": {
                    "type": "string",
                    "enum": ["retopology", "convert"],
                    "description": "Post-processing operation to execute.",
                },
                "model_id": {"type": "string", "description": "Optional explicit post-process model id returned by rhino_2d_to_3d_models."},
                "options": {"type": "object", "description": "Operation options (e.g. {quad, face_limit} for retopology or {target_format} for convert)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["source_package_id", "operation"],
        },
    ),
)


VISION_GENERATION_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rhino_image_models",
        description=(
            "List all registered image models (both built-in and JSON-configured "
            "fal.ai models), including capability descriptors, typed operations, "
            "options, media roles, requires_quote_confirmation, pricing "
            "availability, and catalog_diagnostics. Use this before "
            "rhino_image_estimate / rhino_generate_image to switch models cleanly."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_image_estimate",
        description=(
            "Validate and estimate an image job without submitting to a provider. "
            "Works across all models from rhino_image_models. Models with "
            "requires_quote_confirmation=true return quote_fingerprint and "
            "max_estimated_cost_usd required for rhino_generate_image; legacy "
            "models validate fields/media dry-run and return requires_quote_confirmation=false."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "model": {"type": "string", "description": "Model ID from rhino_image_models, or nano-banana-3 / nano-banana-3-layer-decomposition to follow the configured provider preference. Direct Google uses gemini-nano-banana-3. For fal use google/nano-banana-3. Estimate before submission and honor quote requirements."},
                "operation": {"type": "string", "description": "Operation id from the model descriptor; omit only if unambiguous."},
                "prompt": {"type": "string", "description": "Prompt when declared by the selected operation."},
                "resolution": {"type": "string", "description": "Resolution declared by the operation."},
                "aspect_ratio": {"type": "string", "description": "Aspect ratio declared by the operation."},
                "duration_seconds": {"type": "number", "minimum": -1000000000, "maximum": 1000000000, "description": "Duration only when declared by the operation."},
                "seed": {"type": "integer", "minimum": -9007199254740991, "maximum": 9007199254740991, "description": "Seed when declared by the operation."},
                "options": {"type": "object", "description": "Use the operation descriptor. Direct Nano Banana 3 accepts background (auto, transparent, opaque), output_format (png, jpeg) and thinking_level (minimal, medium, high). Transparency requires PNG. Direct layer decomposition accepts num_layers (3–6) and thinking_level with one primary image."},
                "media": {"type": "array", "items": {"type": "object"}, "description": "Ordered artifact references: {semantic_role, artifact_id, artifact_role}. Use semantic_role='primary_image' (and optional 'reference_image') with artifact_role='image' from rhino_vision_import_image or captures. No paths, URLs or inline bytes."},
                "quote_fingerprint": {"type": "string", "description": "Configured quote fingerprint from rhino_image_estimate; required for configured submission."},
                "max_estimated_cost_usd": {"type": "number", "minimum": 0, "maximum": 1000000000, "description": "Confirmed USD estimate amount from the quote; managed validates exact precision (for variable token-billed experimental models with pricing_basis='variable_estimate', actual provider charges may exceed this confirmation amount)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["model"],
        },
    ),
    Tool(
        name="rhino_generate_image",
        description=(
            "Recommended flagship image generation workflow across all models from "
            "rhino_image_models — including Nano Banana 3 ('nano-banana-3' / "
            "'gemini-nano-banana-3', up to 8K + thinking_level), "
            "'nano-banana-3-layer-decomposition', GPT Image 2.6, FLUX 2, GPT Image 2 Edit, "
            "and legacy sync tiers. Pass source/depth images uniformly via media "
            "([{semantic_role:'primary_image', artifact_id, artifact_role:'image'}]; "
            "import local PNG/JPEG files first with rhino_vision_import_image, or pass "
            "depth_map/captured_viewport artifacts directly). Models with "
            "requires_quote_confirmation=true require quote_fingerprint and "
            "max_estimated_cost_usd from rhino_image_estimate. Returns job_id and state; "
            "poll rhino_image_status then rhino_image_result."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "model": {"type": "string", "description": "Model ID from rhino_image_models, or nano-banana-3 / nano-banana-3-layer-decomposition to follow the configured provider preference. Direct Google uses gemini-nano-banana-3. For fal use google/nano-banana-3. Estimate before submission and honor quote requirements."},
                "operation": {"type": "string", "description": "Operation id from the model descriptor; omit only if unambiguous."},
                "prompt": {"type": "string", "description": "Prompt when declared by the selected operation."},
                "resolution": {"type": "string", "description": "Resolution declared by the operation."},
                "aspect_ratio": {"type": "string", "description": "Aspect ratio declared by the operation."},
                "duration_seconds": {"type": "number", "minimum": -1000000000, "maximum": 1000000000, "description": "Duration only when declared by the operation."},
                "seed": {"type": "integer", "minimum": -9007199254740991, "maximum": 9007199254740991, "description": "Seed when declared by the operation."},
                "options": {"type": "object", "description": "Use the operation descriptor. Direct Nano Banana 3 accepts background (auto, transparent, opaque), output_format (png, jpeg) and thinking_level (minimal, medium, high). Transparency requires PNG. Direct layer decomposition accepts num_layers (3–6) and thinking_level with one primary image."},
                "media": {"type": "array", "items": {"type": "object"}, "description": "Ordered artifact references: {semantic_role, artifact_id, artifact_role}. Use semantic_role='primary_image' (and optional 'reference_image') with artifact_role='image'. No paths, URLs or inline bytes."},
                "quote_fingerprint": {"type": "string", "description": "Configured quote fingerprint from rhino_image_estimate; required when requires_quote_confirmation=true."},
                "max_estimated_cost_usd": {"type": "number", "minimum": 0, "maximum": 1000000000, "description": "Confirmed USD estimate amount from the quote; managed validates exact precision (for variable token-billed experimental models with pricing_basis='variable_estimate', actual provider charges may exceed this confirmation amount)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["model"],
        },
    ),
    Tool(
        name="rhino_image_status",
        description="Read image job status and execution evidence.",
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Canonical image job GUID."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_image_result",
        description="Read image job result artifact and file roles. No inline image bytes.",
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Canonical image job GUID."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_image_cancel",
        description="Stop an image job locally and request remote cancellation. Inspect cancellation metadata: local stop does not imply remote confirmation.",
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Canonical image job GUID."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_image_jobs",
        description="List recent image jobs with execution evidence and request summaries. Default limit is managed by the runtime.",
        inputSchema={
            "type": "object",
            "properties": {
                "limit": {"type": "integer", "description": "Maximum number of jobs to return."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_render_video",
        description=(
            "Submit a video generation job to a registered video provider. "
            "Takes a model id (see rhino_video_models for the catalog), "
            "mode (t2v/i2v/interp/edit/extend), duration, resolution, aspect ratio, "
            "prompt, and descriptor-driven options. Configured defaults and required fields come from operation descriptors. Optional start_frame / "
            "end_frame / reference_frames reference uploaded media by "
            "artifact_id only — inline base64 and local paths are rejected "
            "at the boundary. Returns {job_id, state} immediately; the job "
            "runs in the background. Poll rhino_video_status for progress, "
            "then rhino_video_result once state == 'complete'. Use "
            "rhino_video_estimate to dry-run cost before submitting. "
            "Configured models use operation descriptors and require quote_fingerprint plus max_estimated_cost_usd from a confirmed estimate. Google 3.1 uses Google first with compatible fal fallback for missing or definitively rejected Google credentials, subject to endpoint availability. Direct fal is intentional. Estimate first; pass its estimate_fingerprint and maximum_estimated_cost_usd as max_estimated_cost_usd to bind confirmation to the quoted request, media, routes, and prices. Unknown submissions are never replayed automatically."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "model": {"type": "string", "description": "Use omni for Gemini Omni 1.2 Flash with provider preference, gemini-omni-1.2-flash for Google AI Studio, google/gemini-omni-flash/v1.2 for fal or a full ID from rhino_video_models. Obtain a fresh estimate before submission. A retired model requires an intentional replacement."},
                "operation": {"type": "string", "description": "Operation id from the configured model descriptor; optional if unambiguous."},
                "media": {"type": "array", "items": {"type": "object"}, "description": "Ordered artifact references: {semantic_role, artifact_id, artifact_role}. Cannot combine with legacy frame fields."},
                "mode": {"type": "string", "description": "Use t2v, i2v, interp or Omni edit/extend. Omni requires a prompt and options {}. Omit aspect_ratio for edit/extend and duration_seconds for edit."},
                "duration_seconds": {"type": "number", "minimum": -1000000000, "maximum": 1000000000, "description": "Clip length in seconds (model-dependent — see capability.durations)."},
                "resolution": {"type": "string", "description": "Output resolution (model-dependent — see capability.resolutions)."},
                "aspect_ratio": {"type": "string", "description": "Output aspect ratio (model-dependent — see capability.aspect_ratios)."},
                "source_framing": {"type": "string", "enum": ["fit", "fill"], "description": "Optional automatic source preparation for Veo 3.1 i2v/interp. fit preserves the whole image with black padding; fill center-crops to the output shape. Explicit framing requires the estimate fingerprint and numeric cost cap at submit; originals stay unchanged."},
                "options": {"type": "object", "description": "Provider-specific options. Configured models use typed operation options. Omni takes {} without seed or person_generation. Direct fal Veo options {} uses its fixed profile."},
                "prompt": {"type": "string", "description": "Optional generation prompt."},
                "source_video": {"type": "object", "description": "Required only for Omni edit and extend. Pass a generated or imported MP4 as {kind: 'artifact_id', artifact_id: '<uuid>', role: 'video'}. Do not include image frames."},
                "start_frame": {"type": "object", "description": "Optional input frame for i2v / interp. Shape: {kind: 'artifact_id', artifact_id: '<uuid>', role?: '<role>'}."},
                "end_frame": {"type": "object", "description": "Optional terminal frame for interp mode. Same shape as start_frame."},
                "reference_frames": {"type": "array", "items": {"type": "object"}, "description": "Optional style/identity reference frames. Each entry shares the start_frame shape."},
                "seed": {"type": "integer", "minimum": -9007199254740991, "maximum": 9007199254740991, "description": "Optional deterministic seed."},
                "number_of_videos": {"type": "integer", "description": "Omit or set to 1; v1 policy rejects any other value (CapabilityValidator). Multi-variant generation is not yet supported."},
                "quote_fingerprint": {"type": "string", "description": "Configured fal quote fingerprint from rhino_video_estimate; requires max_estimated_cost_usd."},
                "estimate_fingerprint": {"type": "string", "description": "Fingerprint from rhino_video_estimate. Required with max_estimated_cost_usd when the estimate includes clip_upload_note. Show the notice to the user and obtain confirmation first. A stale quote requires fresh human confirmation."},
                "max_estimated_cost_usd": {"type": "number", "minimum": 0, "maximum": 1000000000, "description": "Maximum authorized estimate in USD for a single route. A cap alone cannot confirm a clip upload notice."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["model"],
        },
    ),
    Tool(
        name="rhino_video_status",
        description=(
            "Read status of a submitted video job. Returns "
            "{job_id, state, progress?, result_artifact_id?, error?}. "
            "Terminal states (complete / error / cancelled / interrupted) "
            "are returned in a successful response — only InvalidRequest "
            "(e.g. unknown job_id) surfaces as an error envelope. Poll "
            "on a 1-2 s interval for active jobs."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Canonical GUID returned by rhino_render_video."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_video_cancel",
        description=(
            "Request cancellation of a submitted video job. Configured jobs also return cancellation metadata distinguishing local stop from remote confirmation. Returns "
            "{job_id, state} reflecting the post-cancel terminal state — "
            "typically 'cancelled', but may be 'complete' if the job "
            "finished between intent and provider acknowledgement."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Canonical GUID of the job to cancel."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_video_result",
        description=(
            "Read terminal result for a complete video job. Returns "
            "{job_id, state, result_artifact_id, files: [{role, path}]}. "
            "Fails with InvalidRequest if the job is not yet 'complete' "
            "or the result artifact is missing. The MP4 + poster frames "
            "are accessible via the returned file paths; no inline bytes."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "job_id": {"type": "string", "description": "Canonical GUID of the complete job."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["job_id"],
        },
    ),
    Tool(
        name="rhino_video_estimate",
        description=(
            "Dry-run cost estimation for a video job. Same body shape as "
            "rhino_render_video (model, mode, duration, resolution, "
            "aspect_ratio, options, optional number_of_videos). Returns "
            "{dollars_usd, model, resolution, duration_seconds, "
            "number_of_videos, breakdown[], pricing}. A null dollars_usd means price unavailable. "
            "Vertex bills the Google Cloud project. Seedance estimates vary with output size and final token usage. "
            "Read pricing_status and pricing_note when present. Configured quotes return quote_fingerprint and max_estimated_cost_usd; confirmed configured submission requires both. No provider submission, "
            "no job created. If clip_upload_note is present, show it to the user and obtain confirmation before submitting with estimate_fingerprint and maximum_estimated_cost_usd as max_estimated_cost_usd. Google 3.1 estimates inspect local source media and return conditional route prices, maximum_estimated_cost_usd, and estimate_fingerprint. Confirm that fingerprint and bound at submission; prices are estimates, not final billing."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "model": {"type": "string", "description": "Full ID from rhino_video_models, or omni to follow the configured provider preference. Use the same request for submission. Omni estimates cover output seconds only and additional token charges may apply."},
                "operation": {"type": "string", "description": "Operation id from the configured model descriptor; optional if unambiguous."},
                "media": {"type": "array", "items": {"type": "object"}, "description": "Ordered artifact references: {semantic_role, artifact_id, artifact_role}. Cannot combine with legacy frame fields."},
                "mode": {"type": "string", "description": "Use t2v, i2v, interp or Omni edit/extend. Omit aspect_ratio for edit/extend and duration_seconds for edit."},
                "duration_seconds": {"type": "number", "minimum": -1000000000, "maximum": 1000000000, "description": "Clip length in seconds."},
                "resolution": {"type": "string", "description": "Output resolution."},
                "aspect_ratio": {"type": "string", "description": "Output aspect ratio."},
                "source_framing": {"type": "string", "enum": ["fit", "fill"], "description": "Optional automatic source preparation for Veo 3.1 i2v/interp. fit adds black padding; fill center-crops. Estimate returns source_preparation evidence bound into the confirmation fingerprint. Omit for legacy requests."},
                "options": {"type": "object", "description": "Provider-specific typed options (same shape as rhino_render_video)."},
                "prompt": {"type": "string", "description": "Optional prompt; included in the confirmed request fingerprint."},
                "source_video": {"type": "object", "description": "Required only for Omni edit and extend. Pass a generated or imported MP4 as {kind: 'artifact_id', artifact_id: '<uuid>', role: 'video'}. Do not include image frames."},
                "start_frame": {"type": "object", "description": "Optional media ref (same shape as rhino_render_video)."},
                "end_frame": {"type": "object", "description": "Optional media ref."},
                "reference_frames": {"type": "array", "items": {"type": "object"}, "description": "Optional reference media refs."},
                "seed": {"type": "integer", "minimum": -9007199254740991, "maximum": 9007199254740991, "description": "Optional seed; included in the confirmed request fingerprint."},
                "number_of_videos": {"type": "integer", "description": "Omit or set to 1; v1 policy rejects any other value (CapabilityValidator)."},
                "quote_fingerprint": {"type": "string", "description": "Configured fal quote fingerprint."},
                "max_estimated_cost_usd": {"type": "number", "minimum": 0, "maximum": 1000000000, "description": "Configured confirmation ceiling in USD."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": ["model"],
        },
    ),
    Tool(
        name="rhino_video_jobs",
        description=(
            "List recent video jobs from the durable ledger. Returns "
            "{jobs: [...], warnings: [...], applied_limit}. Each job "
            "entry: {job_id, state, updated_at, request_summary, "
            "result_artifact_id?, error?}. Default limit 50. Pass "
            "'limit' (positive integer) to override; non-integer or "
            "non-positive values return an InvalidRequest envelope "
            "with field='limit'. 'warnings' describes any malformed "
            "ledger lines surfaced during the read."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "limit": {"type": "integer", "description": "Max jobs to return (positive integer; default 50)."},
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
    Tool(
        name="rhino_video_models",
        description=(
            "List all video models registered with the runtime. Returns "
            "{models: [...]} where each entry: {model_id, provider_name, "
            "pricing_kind, pricing_source, capability: {id, name, status, "
            "resolutions, durations, aspect_ratios, modes, "
            "supports_reference_images, max_reference_images, "
            "must_8s_with}}. Use this to discover supported models, valid "
            "mode/resolution/aspect_ratio/duration combinations, and "
            "reference-image limits before calling rhino_render_video. Configured rows expose operations with request_fields, options, media, constraints and pricing availability. catalog_diagnostics reports catalog errors."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "port": {"type": "integer", "description": "Specific Rhino port to target."},
            },
            "required": [],
        },
    ),
)
