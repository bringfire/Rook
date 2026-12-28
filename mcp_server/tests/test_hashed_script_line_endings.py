"""Scripts that Rook refuses on a hash mismatch must check out as LF everywhere.

The script library and the Canvas Director templates hash the raw bytes of each
script against its manifest, and the manifests record the LF hash. Without an
attribute, a Windows checkout with core.autocrlf=true produces CRLF files, the
installer ships them, and Rook refuses its own scripts.
"""

from __future__ import annotations

import subprocess
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
HASHED_ROOTS = (
    "scripts/rook-library",
    "mcp_server/src/rook/canvas_director_templates/scripts",
)


def _git(*args: str) -> str:
    return subprocess.run(
        ["git", "-C", str(REPO_ROOT), *args],
        check=True, capture_output=True, text=True,
    ).stdout


@pytest.mark.parametrize("root", HASHED_ROOTS)
def test_hashed_scripts_have_lf_attribute(root: str) -> None:
    files = _git("ls-files", "--", root).split()
    assert files, f"no tracked files under {root}"
    for line in _git("check-attr", "eol", "--", *files).strip().splitlines():
        assert line.endswith(": eol: lf"), line
