"""Tests for rook_gh2_reader.extract_topology (Phase 3.3)."""

from __future__ import annotations

import json
import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import rook_gh2_reader as reader  # noqa: E402
from helpers import CLUSTER, guid_item, node, obj, blob  # noqa: E402
from rook_gh2_reader import Refusal  # noqa: E402


def _repo_root() -> Path:
    return Path(__file__).resolve().parents[3]


def test_extract_topology_refuses_non_zip():
    lim = json.loads((_repo_root() / "gh2" / "contracts" / "limits.json").read_text(encoding="utf-8"))
    tbl = json.loads((_repo_root() / "gh2" / "contracts" / "examined-types-table.json").read_text(encoding="utf-8"))
    with pytest.raises(Refusal) as exc:
        reader.extract_topology(b"not a zip", tbl, lim)
    assert exc.value.code == "not_a_zip"


def test_extract_topology_real_phase30_fixtures():
    root = _repo_root()
    fixtures_dir = root / "gh2" / "contracts" / "graphroots-vectors" / "fixtures"
    topo_path = fixtures_dir / "phase3_topology.ghz"
    shared_path = fixtures_dir / "phase3_shared_clusters.ghz"
    assert topo_path.is_file(), f"Missing fixture: {topo_path}"
    assert shared_path.is_file(), f"Missing fixture: {shared_path}"

    lim = json.loads((root / "gh2" / "contracts" / "limits.json").read_text(encoding="utf-8"))
    tbl = json.loads((root / "gh2" / "contracts" / "examined-types-table.json").read_text(encoding="utf-8"))

    topo_res = json.loads(reader.extract_topology(topo_path, tbl, lim).decode("utf-8"))
    assert topo_res["schema"] == "rook.gh2.topology/1"
    assert len(topo_res["documents"]) == 1
    assert len(topo_res["documents"][0]["objects"]) == 14
    assert len(topo_res["documents"][0]["wires"]) == 4

    shared_res = json.loads(reader.extract_topology(shared_path, tbl, lim).decode("utf-8"))
    assert len(shared_res["documents"]) == 2
    c1, c2 = shared_res["documents"][0]["objects"][2], shared_res["documents"][0]["objects"][3]
    assert c1["cluster"]["inner_doc"] == "/2"
    assert c1["cluster"]["stored"] is True
    assert c2["cluster"]["inner_doc"] == "/2"
    assert c2["cluster"]["stored"] is False
    assert set(c1["cluster"]["param_map"].values()) == set(c2["cluster"]["param_map"].values())
