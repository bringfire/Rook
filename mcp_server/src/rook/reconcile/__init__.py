"""Rook 2.0 Pillar 1 deterministic correspondence and lineage reconciliation package."""

from .baseline import (
    extract_suffixed_properties,
    load_before_snapshot,
    load_before_snapshot_from_parquet,
    load_local_snapshot,
    save_local_snapshot,
)
from .constants import (
    IDENTITY_SOURCES,
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_FIELD_NOTE,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    MAX_DERIVED_FROM,
    MAX_DERIVED_FROM_BYTES,
    MAX_ROOK_KEYS,
    MAX_TOTAL_BYTES,
    MAX_VALUE_BYTES,
    encode_derived_from,
    is_valid_canonical_uuid,
    mint_canonical_uuid,
)
from .conventions import ProjectTaxonomy, load_project_conventions, resolve_conventions_path
from .engine import apply_tag_mutations, reconcile_changes
from .live_bridge import (
    MAX_LIVE_OBJECTS,
    LiveBridgeError,
    LiveSceneSnapshot,
    apply_tag_mutations_async,
    capture_live_rhino_snapshot,
    fetch_lineage_frames,
    resolve_unit_scale_to_meters,
)
from .models import (
    CanonicalSnapshotRecord,
    LineageFrame,
    LineageObjectSummary,
    LineageReplaceRecord,
    MatchCandidate,
    MatchOutcome,
    ReconcileReport,
    ShapeMetrics,
    TagMutationItem,
    UnresolvedCluster,
)


def __getattr__(name: str):
    if name in ("IntakeCluster", "cluster_intake_objects", "run_classify_and_tag"):
        from . import intake

        return getattr(intake, name)
    if name == "run_reconcile_changes":
        from . import workflow

        return getattr(workflow, name)
    if name == "run_reconcile_review":
        from . import review

        return getattr(review, name)
    raise AttributeError(f"module {__name__!r} has no attribute {name!r}")

__all__ = [
    "CanonicalSnapshotRecord",
    "IDENTITY_SOURCES",
    "IntakeCluster",
    "KEY_CANONICAL_ID",
    "KEY_DERIVED_FROM",
    "KEY_FIELD_NOTE",
    "KEY_IDENTITY_EPOCH",
    "KEY_IDENTITY_SOURCE",
    "LineageFrame",
    "LineageObjectSummary",
    "LineageReplaceRecord",
    "LiveBridgeError",
    "LiveSceneSnapshot",
    "MAX_DERIVED_FROM",
    "MAX_DERIVED_FROM_BYTES",
    "MAX_LIVE_OBJECTS",
    "MAX_ROOK_KEYS",
    "MAX_TOTAL_BYTES",
    "MAX_VALUE_BYTES",
    "MatchCandidate",
    "MatchOutcome",
    "ProjectTaxonomy",
    "ReconcileReport",
    "ShapeMetrics",
    "TagMutationItem",
    "UnresolvedCluster",
    "apply_tag_mutations",
    "apply_tag_mutations_async",
    "capture_live_rhino_snapshot",
    "cluster_intake_objects",
    "encode_derived_from",
    "extract_suffixed_properties",
    "fetch_lineage_frames",
    "is_valid_canonical_uuid",
    "load_before_snapshot",
    "load_before_snapshot_from_parquet",
    "load_local_snapshot",
    "load_project_conventions",
    "mint_canonical_uuid",
    "reconcile_changes",
    "resolve_conventions_path",
    "resolve_unit_scale_to_meters",
    "run_classify_and_tag",
    "run_reconcile_changes",
    "run_reconcile_review",
    "save_local_snapshot",
]
