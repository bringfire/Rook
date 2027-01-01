"""Source-level guards for what counts as an unused block.

The native plug-in only runs inside Rhino; the behaviour itself is tested in
``test_block_purge_live.py``.
"""

from __future__ import annotations

from .test_layer_object_tools_native_source import NATIVE, _extract_function, _read


def _body(signature: str) -> str:
    source = _read(NATIVE / "Handlers" / "BlocksHandler.cpp")
    return " ".join(_extract_function(source, signature).split())


def test_unused_looks_inside_other_blocks_too() -> None:
    # 0 would only see the instances placed in the model on their own.
    assert "return !def->InUse(1);" in _body("static bool IsUnused(")


def test_purge_deletes_containers_first_and_reports_what_is_gone() -> None:
    body = _body("void HandleBlockPurge(")
    assert "GetReferences(" not in body
    containers = body.index("GetContainers(containers) > 0) continue;")
    delete = body.index("DeleteInstanceDefinition(")
    report = body.index("if (!isGone(entry.first)) continue; purgedNames.push_back(entry.second);")
    assert containers < delete < report


def test_merge_does_not_promise_a_purge_without_looking() -> None:
    body = _body("void HandleBlockMerge(")
    assert 'sj["purgeable"] = true' not in body
    assert "isPlacedAfterMerge(containers[i])" in body
    assert "IsUnused(pSrcDef)" in body
