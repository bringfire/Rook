from __future__ import annotations

import asyncio
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET

import pytest

from rook import server


REPO_ROOT = Path(__file__).resolve().parents[2]
DOCS_DIR = REPO_ROOT / "docs" / "gh2-curriculum"
ASSETS_DIR = DOCS_DIR / "assets"
CURRICULUM_DIR = REPO_ROOT / "knowledge" / "gh2" / "examples" / "curriculum"
SKILL_MIRROR_ROOTS = (
    REPO_ROOT / ".agents" / "skills",
    REPO_ROOT / ".claude" / "skills",
    REPO_ROOT / "installer" / "agent-assets" / "codex-skills",
)

MCNEEL_VERBATIM_MARKERS = (
    "Copyright (c) Robert McNeel",
    "Robert McNeel & Associates",
    "All Rights Reserved. McNeel",
)


def _split_frontmatter(text: str) -> tuple[dict[str, str], str]:
    normalized = text.replace("\r\n", "\n")
    assert normalized.startswith("---\n"), "Expected YAML frontmatter"
    _, fm_raw, body = normalized.split("---\n", 2)
    meta: dict[str, str] = {}
    current_key: str | None = None
    for raw_line in fm_raw.splitlines():
        line = raw_line.rstrip()
        if not line.strip():
            continue
        if raw_line.startswith("  ") and ":" in raw_line and current_key == "sidebar":
            sub_k, _, sub_v = raw_line.strip().partition(":")
            meta[f"sidebar.{sub_k.strip()}"] = sub_v.strip()
        elif raw_line.startswith("  ") and current_key is not None:
            meta[current_key] = f"{meta.get(current_key, '')} {raw_line.strip()}".strip()
        elif ":" in line:
            k, _, v = line.partition(":")
            current_key = k.strip()
            val = v.strip()
            if val == ">":
                val = ""
            meta[current_key] = val.strip('"').strip("'")
    return meta, body


def test_gh2_docs_manifest_and_sidebar_cover_all_pages_and_assets() -> None:
    manifest = json.loads((DOCS_DIR / "manifest.json").read_text(encoding="utf-8"))
    pages = manifest["pages"]
    assets = manifest["assets"]
    downloads = manifest["downloads"]

    assert len(pages) == 10
    assert len(assets) == 3
    assert len(downloads) == 7

    orders = [int(p["order"]) for p in pages]
    assert orders == list(range(1, 11))

    for entry in pages:
        src = DOCS_DIR / entry["source"]
        assert src.is_file(), f"Missing doc page {src}"
        assert entry["url"].startswith("/rook-release/modules/grasshopper2/")
        assert entry["url"].endswith("/")

    for entry in assets:
        src = DOCS_DIR / entry["source"]
        assert src.is_file(), f"Missing SVG asset {src}"
        assert entry["url"].startswith("/rook-release/assets/gh2/")

    for entry in downloads:
        src = (DOCS_DIR / entry["source"]).resolve()
        assert src.is_file(), f"Missing .ghz download {src}"
        assert src.parent == CURRICULUM_DIR
        assert entry["url"].startswith("/rook-release/downloads/gh2/")

    snippet = (DOCS_DIR / "sidebar-snippet.mjs").read_text(encoding="utf-8")
    assert "export const grasshopper2SidebarGroup" in snippet
    positions = [snippet.index(f"slug: '{p['slug']}'") for p in pages]
    assert positions == sorted(positions)


def test_gh2_staged_pages_have_valid_frontmatter_links_and_clean_room_prose() -> None:
    manifest = json.loads((DOCS_DIR / "manifest.json").read_text(encoding="utf-8"))
    valid_page_urls = {p["url"] for p in manifest["pages"]}
    valid_asset_urls = {a["url"] for a in manifest["assets"]}
    valid_download_urls = {d["url"] for d in manifest["downloads"]}

    doc_link_re = re.compile(r"\]\((/rook-release/modules/grasshopper2[^)\s]*)\)")
    asset_link_re = re.compile(r"\((/rook-release/assets/gh2/[^)\s]+)\)")
    download_link_re = re.compile(r"\((/rook-release/downloads/gh2/[^)\s]+)\)")

    for entry in manifest["pages"]:
        text = (DOCS_DIR / entry["source"]).read_text(encoding="utf-8")
        meta, body = _split_frontmatter(text)

        assert meta.get("title"), f"Missing title in {entry['source']}"
        assert meta.get("description"), f"Missing description in {entry['source']}"
        assert int(meta["sidebar.order"]) == int(entry["order"])
        assert "```mermaid" not in text.lower()

        for marker in MCNEEL_VERBATIM_MARKERS:
            assert marker not in text

        for target in doc_link_re.findall(body):
            assert target.endswith("/"), f"Missing trailing slash on {target} in {entry['source']}"
            assert target in valid_page_urls, f"Broken doc link {target} in {entry['source']}"

        for target in asset_link_re.findall(body):
            assert target in valid_asset_urls, f"Broken asset link {target} in {entry['source']}"

        for target in download_link_re.findall(body):
            assert target in valid_download_urls, f"Broken download link {target} in {entry['source']}"


def test_gh2_svgs_are_well_formed_accessible_and_self_contained() -> None:
    svg_files = sorted(ASSETS_DIR.glob("*.svg"))
    assert len(svg_files) == 3

    for svg_path in svg_files:
        raw = svg_path.read_text(encoding="utf-8")
        root = ET.fromstring(raw)
        assert root.tag.endswith("svg")
        assert root.attrib.get("viewBox"), f"Missing viewBox on {svg_path.name}"
        titles = [el for el in root.iter() if el.tag.endswith("title")]
        assert titles and (titles[0].text or "").strip(), f"Missing <title> in {svg_path.name}"
        scripts = [el for el in root.iter() if el.tag.endswith("script")]
        assert not scripts, f"Unexpected <script> in {svg_path.name}"
        stripped = raw.replace('xmlns="http://www.w3.org/2000/svg"', "")
        assert "http://" not in stripped.lower() and "https://" not in stripped.lower()


def test_grasshopper2_skill_mirrors_and_gh1_handoffs_preserve_stage_guard() -> None:
    mirrored = [
        (root / "grasshopper2" / "SKILL.md").read_bytes()
        for root in SKILL_MIRROR_ROOTS
    ]
    assert mirrored[0]
    assert mirrored[1:] == mirrored[:-1]

    skill_text = mirrored[0].decode("utf-8")
    meta, _ = _split_frontmatter(skill_text)
    assert meta.get("name") == "grasshopper2"
    assert meta.get("description")

    for required in (
        "Grasshopper generation",
        'Never map "Rhino 9" blindly to `gh2_*`',
        "read-only `design` or `plan` stage",
        "strict read-only four-tool allowlist",
        "gh2_knowledge_query",
        "gh2_library",
        "gh2_snapshot",
        "gh2_edit",
        "gh2_bake",
        "gh2_provenance",
        "Rook.Gh2.Reader.Cli topology <file> --table gh2/contracts/examined-types-table.json --limits gh2/contracts/limits.json",
        "knowledge\\gh2\\examples\\curriculum",
        "unit-01-basics-and-editing.ghz",
        "unit-02-datatrees-and-modifiers.ghz",
        "unit-03-metadata-pipelines.ghz",
        "unit-04-rhino-referencing.ghz",
        "unit-05-scripting-csharp-py3.ghz",
        "unit-06-clusters-and-groups.ghz",
        "unit-07-baking-provenance-graphroots.ghz",
        "gh2_knowledge_index",
        "gh2_record_learning",
        "Live canvas first",
        "never hand-edit `.ghz` on disk",
        "`isActiveCanvas: true`",
        "defaults to `show_on_canvas=true`",
        "gh2_edit(doc_identity=..., expected_epoch=..., ops=[], solve=True)` (execution stage only)",
        'gh2_errors(doc_identity=..., severity="error")` and confirm `totalMatching` is 0',
        "not per GH2 document",
    ):
        assert required in skill_text

    assert (REPO_ROOT / "gh2" / "contracts" / "examined-types-table.json").is_file()
    assert (REPO_ROOT / "gh2" / "contracts" / "limits.json").is_file()

    # Every gh2_* / gh_* tool token referenced in docs, SVGs, or skills MUST exist in the live catalog!
    live_tool_names = {tool.name for tool in asyncio.run(server._all_live_tools())}
    tool_ref_re = re.compile(r"\b(gh2?_[a-z0-9_]+)\b(?!\*)")
    for source_path in (
        *sorted(DOCS_DIR.glob("*.md")),
        *sorted(ASSETS_DIR.glob("*.svg")),
        SKILL_MIRROR_ROOTS[0] / "grasshopper2" / "SKILL.md",
    ):
        text = source_path.read_text(encoding="utf-8")
        for token in tool_ref_re.findall(text):
            if token in live_tool_names:
                continue
            pytest.fail(f"Non-existent GH tool token {token!r} referenced in {source_path.name}")

    for gh1_skill in ("design-grasshopper", "plan-grasshopper", "execute-grasshopper"):
        text = (SKILL_MIRROR_ROOTS[0] / gh1_skill / "SKILL.md").read_text(encoding="utf-8")
        assert "../grasshopper2/SKILL.md" in text
        if gh1_skill in ("design-grasshopper", "plan-grasshopper"):
            assert "staying strictly read-only" in text
            assert "no mutations or knowledge writes" in text
        else:
            assert "use the `gh2_*` tool surface" in text
