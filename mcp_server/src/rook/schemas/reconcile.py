"""MCP tool schemas for Rook 2.0 Pillar 3 intake and pre-publish reconciliation."""

from __future__ import annotations

from mcp.types import Tool

RECONCILE_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="rook_classify_and_tag",
        description=(
            "Cluster untagged single-layer Rhino geometry using CSceneGraph and RookBIM datums, "
            "classify subsystem/role/material_intent/category against .rook/conventions.yaml via "
            "DecisionProvider, and preview (`dry_run=true` default) or atomically apply UserStrings "
            "tags and initial rook:canonical_id UUIDs in one UndoScope."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "dry_run": {
                    "type": "boolean",
                    "default": True,
                    "description": "Preview classifications without mutating the Rhino document (default true).",
                },
                "layer": {
                    "type": "string",
                    "description": "Optional exact layer filter (case-insensitive full path or leaf name, e.g. 'A3US').",
                },
                "layer_prefix": {
                    "type": "string",
                    "description": "Optional layer prefix filter (case-insensitive full path or leaf prefix, e.g. 'A3US' matches 'A3US', 'A3USK', 'A3USLASI').",
                },
                "ids": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Optional explicit Rhino object GUIDs to classify and tag.",
                },
                "conventions_path": {
                    "type": "string",
                    "description": "Optional path to .rook/conventions.yaml inside project_root.",
                },
                "project_root": {
                    "type": "string",
                    "description": "Optional workspace root directory for .rook/conventions.yaml and checkpoints.",
                },
                "snapshot_path": {
                    "type": "string",
                    "description": "Optional explicit path to last_reconcile_snapshot.json inside project_root.",
                },
                "only_untagged": {
                    "type": "boolean",
                    "default": True,
                    "description": "When ids is omitted, classify only objects missing role or subsystem.",
                },
                "preserve_existing_tags": {
                    "type": "boolean",
                    "default": True,
                    "description": "Preserve already-present semantic tags instead of overwriting them.",
                },
                "include_unlisted": {
                    "type": "boolean",
                    "default": False,
                    "description": "Include hidden or turned-off layer objects in discovery.",
                },
                "max_clusters": {
                    "type": "integer",
                    "default": 50,
                    "minimum": 1,
                    "maximum": 250,
                    "description": "Maximum geometric clusters evaluated per pass.",
                },
                "cluster_offset": {
                    "type": "integer",
                    "default": 0,
                    "minimum": 0,
                    "description": "Zero-based pagination offset into the deterministically sorted cluster list.",
                },
                "initialize_baseline": {
                    "type": "boolean",
                    "description": "Optional explicit override for creating .rook/last_reconcile_snapshot.json on apply (default auto: only on complete unfiltered passes).",
                },
                "use_decision_provider": {
                    "type": "boolean",
                    "default": True,
                    "description": "Use configured BYOK DecisionProvider (Gemini Decision 2, TypeSafe Jev, or uncalibrated fallback).",
                },
                "confirmations": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "cluster_id": {"type": "string"},
                            "layer": {"type": "string"},
                            "object_ids": {
                                "type": "array",
                                "items": {"type": "string"},
                                "minItems": 1,
                            },
                            "action": {"type": "string", "enum": ["approve", "override", "skip"]},
                            "subsystem": {"type": "string"},
                            "role": {"type": "string"},
                            "material_intent": {"type": "string"},
                            "category": {"type": "string"},
                        },
                        "additionalProperties": False,
                    },
                    "description": "Explicit approvals/overrides targeting exactly one selector per item: 'cluster_id', exact 'layer', or 'object_ids'.",
                },
                "apply_auto_only": {
                    "type": "boolean",
                    "default": False,
                    "description": "When dry_run=false and confirmations remain, apply only auto_tagged + confirmed clusters.",
                },
                "emit_gh2_handoff": {
                    "type": "boolean",
                    "default": False,
                    "description": "Include a non-mutating GH2 Pear.MetaData wrapper recipe in the output.",
                },
                "document_serial_number": {
                    "type": "integer",
                    "description": "Optional Rhino documentSerialNumber custody lock.",
                },
                "expected_host_generation_id": {
                    "type": "string",
                    "description": "Optional Rhino hostGenerationId custody lock.",
                },
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rook_reconcile_changes",
        description=(
            "Reconcile live Rhino geometry against a Speckle Parquet v4 baseline or .rook/last_reconcile_snapshot.json "
            "across Exact/Copy-Dedup (Pass 1), CLineageObserver transactions (Pass 2), Class-Scoped Hungarian matching "
            "(Pass 3), and calibrated DecisionProvider adjudication. Returns a 3-bucket Reconciliation Receipt and "
            "speckle_publish handoff (`dry_run=true` default)."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "dry_run": {
                    "type": "boolean",
                    "default": True,
                    "description": "Preview the 3-bucket Reconciliation Receipt without mutating Rhino or checkpoints (default true).",
                },
                "project_root": {
                    "type": "string",
                    "description": "Workspace root directory anchoring .rook/last_reconcile_snapshot.json.",
                },
                "snapshot_path": {
                    "type": "string",
                    "description": "Optional explicit path to last_reconcile_snapshot.json.",
                },
                "speckle_bundle_dir": {
                    "type": "string",
                    "description": "Optional cached Speckle Parquet v4 bundle directory under Rook Speckle data root.",
                },
                "project_id": {"type": "string", "description": "Optional Speckle project ID for cached Parquet baseline."},
                "model_id": {"type": "string", "description": "Optional Speckle model ID for cached Parquet baseline."},
                "version_id": {"type": "string", "description": "Optional Speckle version ID for cached Parquet baseline."},
                "server": {"type": "string", "description": "Optional Speckle server origin when resolving cached bundle."},
                "account_id": {"type": "string", "description": "Optional Speckle account ID."},
                "user_email": {"type": "string", "description": "Optional Speckle user email."},
                "initialize_baseline": {
                    "type": "boolean",
                    "default": False,
                    "description": "When no baseline exists and dry_run=false, mint initial canonical IDs and write baseline.",
                },
                "skip_locked_on_init": {
                    "type": "boolean",
                    "default": False,
                    "description": "When initialize_baseline=true and dry_run=false, exclude locked objects from baseline initialization so snapshots finalize cleanly (default false).",
                },
                "include_unlisted": {
                    "type": "boolean",
                    "default": False,
                    "description": "Include hidden or turned-off layer objects in reconciliation.",
                },
                "use_decision_provider": {
                    "type": "boolean",
                    "default": True,
                    "description": "Evaluate unresolved shortlists via configured DecisionProvider.",
                },
                "confirmations": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "after_uuid": {"type": "string"},
                            "action": {"type": "string", "enum": ["match", "new_element", "skip"]},
                            "before_canonical_id": {"type": "string"},
                            "carry_field_note": {"type": "boolean"},
                            "allow_arbitrary_before": {"type": "boolean", "default": False},
                        },
                        "required": ["after_uuid", "action"],
                        "additionalProperties": False,
                    },
                    "description": "Explicit 1-click confirmations resolving items in needs_confirmation.",
                },
                "apply_auto_only": {
                    "type": "boolean",
                    "default": False,
                    "description": "Apply already-resolved auto/confirmed mutations even if some proposals stay pending (skips finalizing snapshot).",
                },
                "document_serial_number": {
                    "type": "integer",
                    "description": "Optional Rhino documentSerialNumber custody lock.",
                },
                "expected_host_generation_id": {
                    "type": "string",
                    "description": "Optional Rhino hostGenerationId custody lock.",
                },
            },
            "additionalProperties": False,
        },
    ),
    Tool(
        name="rook_reconcile_review",
        description=(
            "Interactive zero-LLM review companion for .rook/reconcile_review.json sessions emitted by "
            "rook_reconcile_changes(dry_run=true). Supports risk-grouped status, native 3D ghost overlay "
            "focus + camera framing in Rhino, per-item resolve with auto-advance, routine-only batch accept, "
            "clear_overlay, and deterministic zero-LLM commit with full live custody verification."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "action": {
                    "type": "string",
                    "enum": ["status", "focus", "resolve", "accept_routine", "clear_overlay", "commit"],
                    "default": "status",
                    "description": "Review action to execute.",
                },
                "item_id": {
                    "type": "string",
                    "description": "Short review item handle (e.g. 'ITEM-1') for focus or resolve.",
                },
                "after_uuid": {
                    "type": "string",
                    "description": "Optional Rhino object GUID alias for item_id.",
                },
                "decision": {
                    "type": "string",
                    "enum": ["match", "new_element", "skip"],
                    "description": "Human decision when action='resolve'.",
                },
                "candidate_label": {
                    "type": "string",
                    "description": "Short candidate label (e.g. 'C1') when decision='match'.",
                },
                "before_canonical_id": {
                    "type": "string",
                    "description": "Explicit baseline canonical UUID when decision='match'.",
                },
                "carry_field_note": {
                    "type": "boolean",
                    "description": "Explicit boolean required when resolving a critical_field_note item as 'match'.",
                },
                "allow_arbitrary_before": {
                    "type": "boolean",
                    "default": False,
                    "description": "Allow matching outside the candidate shortlist when decision='match'.",
                },
                "auto_advance": {
                    "type": "boolean",
                    "default": True,
                    "description": "Automatically focus the next pending item after resolve/accept_routine.",
                },
                "frame_camera": {
                    "type": "boolean",
                    "default": True,
                    "description": "Frame Rhino's active viewport around the target and ghost candidates.",
                },
                "capture_viewport": {
                    "type": "boolean",
                    "default": False,
                    "description": (
                        "When action='focus', also capture a PNG in the shape of the viewport "
                        "(viewport_image_path). Without a picture, viewport_image_error says why."
                    ),
                },
                "apply_auto_only": {
                    "type": "boolean",
                    "default": False,
                    "description": "When action='commit', apply resolved/auto mutations even if items remain pending.",
                },
                "project_root": {
                    "type": "string",
                    "description": "Workspace root directory anchoring .rook/reconcile_review.json.",
                },
                "snapshot_path": {
                    "type": "string",
                    "description": "Optional path to last_reconcile_snapshot.json used to anchor the review directory.",
                },
                "review_path": {
                    "type": "string",
                    "description": "Optional explicit path to reconcile_review.json inside project_root or saved doc dir.",
                },
                "document_serial_number": {
                    "type": "integer",
                    "description": "Optional Rhino documentSerialNumber for clear_overlay.",
                },
            },
            "required": ["action"],
            "additionalProperties": False,
        },
    ),
)
