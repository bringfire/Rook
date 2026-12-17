"""CLI entry point for building the offline GH2 SQLite FTS5 knowledge index."""

from __future__ import annotations

import argparse
import json
import sys

from .models import CorpusRootError
from .service import build_offline_knowledge_index


def _safe_stderr(msg: str) -> None:
    encoding = getattr(sys.stderr, "encoding", None) or "utf-8"
    safe = msg.encode(encoding, errors="replace").decode(encoding, errors="replace")
    print(safe, file=sys.stderr)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build the offline GH2 SQLite FTS5 knowledge index.")
    parser.add_argument("--storage-root", default=None, help="Override GH2 data directory for gh2-knowledge.sqlite3")
    parser.add_argument("--bundled-root", default=None, help="Override bundled knowledge/gh2 directory")
    parser.add_argument("--rhino9-gh2-dir", default=None, help="Override Rhino 9 Grasshopper2 directory")
    parser.add_argument("--no-examples", action="store_true", help="Skip indexing Rhino 9 example .ghz files")
    parser.add_argument("--no-sdk-xml", action="store_true", help="Skip indexing Rhino 9 Grasshopper2.xml SDK docs")
    parser.add_argument(
        "--force-rebuild",
        action="store_true",
        help="Force re-indexing all offline sources (also clears any previously indexed live_library rows, matching gh2_knowledge_index force_rebuild).",
    )
    args = parser.parse_args(argv)

    try:
        summary = build_offline_knowledge_index(
            storage_root=args.storage_root,
            bundled_root=args.bundled_root,
            explicit_rhino9_dir=args.rhino9_gh2_dir,
            include_examples=not args.no_examples,
            include_sdk_xml=not args.no_sdk_xml,
            force_rebuild=args.force_rebuild,
        )
    except CorpusRootError as exc:
        _safe_stderr(f"ERROR ({exc.error_code}): {exc.message}")
        return 1
    except Exception as exc:
        _safe_stderr(f"ERROR: Failed to build offline GH2 knowledge index: {exc}")
        return 1

    print(json.dumps(summary, ensure_ascii=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
