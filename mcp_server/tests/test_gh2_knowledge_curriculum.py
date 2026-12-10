"""Phase 4.1 validation: 27 clean-room notes, 7 curriculum .ghz parity, and IP audit."""

from __future__ import annotations

import asyncio
import base64
import hashlib
import json
import subprocess
from pathlib import Path

from rook import server
from rook.gh2_index.contracts import ensure_gh2_imports, load_contracts
from rook.gh2_knowledge import models, store

_REPO_ROOT = Path(__file__).resolve().parents[2]
_KNOWLEDGE_GH2 = _REPO_ROOT / "knowledge" / "gh2"
_DEBUG_CLI = _REPO_ROOT / "gh2" / "reader-cs" / "Rook.Gh2.Reader.Cli" / "bin" / "Debug" / "net8.0" / "Rook.Gh2.Reader.Cli.exe"


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def test_curated_notes_manifest_schema_and_size_bounds():
    manifest = json.loads((_KNOWLEDGE_GH2 / "manifest.json").read_text(encoding="utf-8"))
    assert manifest["schemaVersion"] == models.KNOWLEDGE_SCHEMA_VERSION
    assert manifest["noteCount"] >= 25
    assert len(manifest["curriculumUnits"]) == 7

    note_files = sorted((_KNOWLEDGE_GH2 / "notes").rglob("*.json"))
    assert len(note_files) == manifest["noteCount"]
    seen_ids: set[str] = set()

    for path in note_files:
        raw_bytes = path.read_bytes()
        assert len(raw_bytes) <= models.MAX_USER_NOTE_UTF8_BYTES
        payload = json.loads(raw_bytes.decode("utf-8"))
        assert payload["schemaVersion"] == models.NOTE_SCHEMA_VERSION
        nid = models.validate_note_id(payload["noteId"])
        assert nid not in seen_ids, f"Duplicate noteId {nid}"
        seen_ids.add(nid)
        assert payload["noteType"] in models.VALID_RECORD_NOTE_TYPES
        assert isinstance(payload["title"], str) and payload["title"].strip()
        assert payload.get("contentSha256") == models.canonical_note_sha256(payload), f"Digest mismatch on {path}"
        tiers = payload["tiers"]
        assert isinstance(tiers, dict)
        assert isinstance(tiers["quick"], str) and tiers["quick"].strip()
        assert isinstance(tiers["context"], str) and tiers["context"].strip()
        assert isinstance(tiers["errors"], list)
        assert isinstance(tiers["raw"], dict)

    manifest_notes = {entry["noteId"]: entry for entry in (manifest.get("notes") or [])}
    assert len(manifest_notes) == manifest["noteCount"]
    assert set(manifest_notes) == seen_ids
    unit_digests = manifest.get("curriculumUnitDigests") or {}
    for unit_name in manifest["curriculumUnits"]:
        assert unit_digests.get(unit_name) == _sha256_file(_KNOWLEDGE_GH2 / "examples" / "curriculum" / unit_name)


def test_seven_curriculum_ghz_csharp_and_python_topology_byte_parity():
    manifest = json.loads((_KNOWLEDGE_GH2 / "manifest.json").read_text(encoding="utf-8"))
    curriculum_dir = _KNOWLEDGE_GH2 / "examples" / "curriculum"
    assert _DEBUG_CLI.is_file(), f"Missing checkout Debug CLI: {_DEBUG_CLI}"

    ensure_gh2_imports()
    import rook_gh2_reader as py_reader  # noqa: PLC0415

    table_path = _REPO_ROOT / "gh2" / "contracts" / "examined-types-table.json"
    limits_path = _REPO_ROOT / "gh2" / "contracts" / "limits.json"
    table, limits, *_ = load_contracts()

    for unit_name in manifest["curriculumUnits"]:
        ghz_path = curriculum_dir / unit_name
        assert ghz_path.is_file(), f"Missing curriculum archive: {ghz_path}"

        py_bytes = py_reader.extract_topology(ghz_path, table, limits)
        proc = subprocess.run(
            [str(_DEBUG_CLI), "topology", str(ghz_path), "--table", str(table_path), "--limits", str(limits_path)],
            capture_output=True,
            check=False,
        )
        assert proc.returncode == 0, f"C# CLI failed on {unit_name}: exit={proc.returncode} err={proc.stderr.decode('utf-8', errors='replace')}"
        assert proc.stdout == py_bytes, f"C#/Python byte parity mismatch on {unit_name}"

        parsed = json.loads(py_bytes.decode("utf-8"))
        assert len(parsed.get("documents") or []) >= 1
        assert len(parsed["documents"][0].get("objects") or []) >= 2


def test_curriculum_clean_room_audit_and_indexing(monkeypatch, tmp_path):
    # 1. Zero SQLite artifacts or McNeel verbatim documentation strings under knowledge/gh2 or GH2 tests
    assert not list(_KNOWLEDGE_GH2.rglob("*.sqlite*"))
    forbidden_markers = (
        base64.b64decode(b"QXV0aG9yOiBSb2JlcnQgTWNOZWVsICYgQXNzb2NpYXRlcw==").decode("ascii"),
        base64.b64decode(b"KGlnbm9yZWQsIHRoZSBmaWxlbmFtZSBpcyB0aGUgYWN0dWFsIHdvcmQp").decode("ascii"),
    )
    scan_paths = list(sorted(_KNOWLEDGE_GH2.rglob("*.json"))) + list(
        sorted((_REPO_ROOT / "mcp_server" / "tests").glob("test_gh2_knowledge*.py"))
    )
    for text_file in scan_paths:
        content = text_file.read_text(encoding="utf-8")
        for marker in forbidden_markers:
            assert marker not in content, f"Forbidden McNeel marker in {text_file}"

    r9_examples = Path(models.DEFAULT_RHINO9_GH2_DIR) / "Documentation" / "English" / "Example Files"
    if r9_examples.is_dir():
        vendor_hashes = {_sha256_file(p) for p in r9_examples.glob("*.ghz")}
        for ghz in (_KNOWLEDGE_GH2 / "examples" / "curriculum").glob("*.ghz"):
            assert _sha256_file(ghz) not in vendor_hashes, f"Curriculum archive duplicates vendor binary: {ghz}"

    # 2. Index curated notes + 7 curriculum .ghz cleanly (offline, empty Rhino 9 corpus)
    data_dir = tmp_path / "data"
    empty_r9 = tmp_path / "r9_empty"
    empty_r9.mkdir()
    monkeypatch.delenv("ROOK_MCP_TOOL_PROFILE", raising=False)
    monkeypatch.setenv("ROOK_GH2_DATA_DIR", str(data_dir))
    monkeypatch.setenv("ROOK_RHINO9_GH2_DIR", str(empty_r9))

    res = asyncio.run(server.call_tool("gh2_knowledge_index", {}))
    payload = json.loads(res[0].text)
    assert payload["countsBySource"]["curated_note"] >= 27
    assert payload["countsBySource"]["curriculum_ghz"] == 7
    assert payload["skippedCount"] == 0

    for unit_name in json.loads((_KNOWLEDGE_GH2 / "manifest.json").read_text(encoding="utf-8"))["curriculumUnits"]:
        ghz_file = _KNOWLEDGE_GH2 / "examples" / "curriculum" / unit_name
        expected_sha = _sha256_file(ghz_file)
        q = store.query_knowledge(query=ghz_file.stem, tier="raw", storage_root=data_dir)
        assert q["totalHits"] >= 1, f"Missing knowledge hits for {ghz_file.stem}"
        curr_hit = next(it for it in q["items"] if it["sourceKind"] == "curriculum_ghz")
        assert curr_hit["content"]["raw"]["fileSha256"] == expected_sha
