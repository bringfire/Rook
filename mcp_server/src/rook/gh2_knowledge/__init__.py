"""Slice 4 Grasshopper 2 knowledge store, corpus indexing, and learning capture."""

from .models import DB_FILENAME, KNOWLEDGE_SCHEMA_VERSION, USER_NOTES_DIRNAME
from .service import (
    build_offline_knowledge_index,
    handle_knowledge_index,
    handle_knowledge_query,
    handle_record_learning,
)
from .store import resolve_bundled_gh2_knowledge_root

__all__ = [
    "DB_FILENAME",
    "KNOWLEDGE_SCHEMA_VERSION",
    "USER_NOTES_DIRNAME",
    "build_offline_knowledge_index",
    "handle_knowledge_index",
    "handle_knowledge_query",
    "handle_record_learning",
    "resolve_bundled_gh2_knowledge_root",
]
