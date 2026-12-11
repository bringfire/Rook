"""Strangler Fig dispatch registration facade for Rook × Speckle Phase 1, 2A & 2B-2a tools.

Literal `register_handlers({...})` names here are parsed by both runtime
`dispatch_registry` and the no-import static AST audit in `agent/external_mcp.py`.
"""

from __future__ import annotations

from ..dispatch_registry import register_handlers
from ..speckle.impl import (
    handle_speckle_accounts,
    handle_speckle_diff,
    handle_speckle_lineage,
    handle_speckle_models,
    handle_speckle_projects,
    handle_speckle_publish,
    handle_speckle_pull_context,
    handle_speckle_query,
    handle_speckle_session_inspect,
    handle_speckle_status,
    handle_speckle_versions,
)

register_handlers(
    {
        "speckle_accounts": handle_speckle_accounts,
        "speckle_projects": handle_speckle_projects,
        "speckle_models": handle_speckle_models,
        "speckle_versions": handle_speckle_versions,
        "speckle_query": handle_speckle_query,
        "speckle_diff": handle_speckle_diff,
        "speckle_status": handle_speckle_status,
        "speckle_lineage": handle_speckle_lineage,
        "speckle_session_inspect": handle_speckle_session_inspect,
        "speckle_pull_context": handle_speckle_pull_context,
        "speckle_publish": handle_speckle_publish,
    }
)
