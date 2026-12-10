"""Local Rhino 9 documentation, Grasshopper2.xml, and .ghz corpus parsers."""

from __future__ import annotations

import contextlib
import hashlib
import io
import json
import os
import re
import stat
import sys
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterator

from rook.gh2_index.contracts import ensure_gh2_imports, load_contracts

from .models import (
    DEFAULT_RHINO9_GH2_DIR,
    SOURCE_PRIORITY,
    CorpusRootError,
    IndexSkip,
    KnowledgeRecord,
)

_RECOGNIZED_DOC_HEADERS = frozenset(
    {
        "Id",
        "Title",
        "Category",
        "Word",
        "Plural",
        "Class",
        "Simple",
        "Advanced",
        "Definition",
        "Keywords",
        "Examples",
        "IPA",
        "Internal",
        "External",
        "Author",
        "Notes",
        "AutoLink",
        "State",
    }
)

_ALLOWED_XML_PREFIXES: tuple[str, ...] = (
    "Grasshopper2.Data.",
    "Grasshopper2.Doc.",
    "Grasshopper2.Types.",
    "Grasshopper2.Parameters.",
    "Grasshopper2.Components.",
    "Grasshopper2.Bake.",
    "Grasshopper2.Geometry.",
    "Grasshopper2.Expressions.",
    "Grasshopper2.Display.",
    "GrasshopperIO.",
)

_EXCLUDED_XML_PREFIXES: tuple[str, ...] = (
    "Grasshopper2.UI.",
    "Grasshopper2.Eto.",
    "Grasshopper2.Imaging.",
)

_MEMBER_KIND_MAP: dict[str, str] = {
    "T": "sdk_type",
    "M": "sdk_member",
    "P": "sdk_member",
    "F": "sdk_member",
    "E": "sdk_member",
}


def _now_utc() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def _slug_text(value: str) -> str:
    slug = re.sub(r"[^a-z0-9]+", "_", value.strip().lower()).strip("_")
    return slug or hashlib.sha256(value.encode("utf-8")).hexdigest()[:12]


def _clean_doc_prose(text: str) -> str:
    cleaned = text.replace("\\:", ":").replace("\r\n", "\n")
    cleaned = re.sub(r"\n{3,}", "\n\n", cleaned)
    return cleaned.strip()


def _parse_header_doc(text: str) -> dict[str, str]:
    """Parse McNeel key-value multi-line header docs with strict header boundaries."""
    fields: dict[str, list[str]] = {}
    current_key: str | None = None
    header_re = re.compile(r"^([A-Za-z][A-Za-z0-9]*):(?:\s*(.*))?$")

    for raw_line in text.splitlines():
        match = header_re.match(raw_line)
        if match and match.group(1) in _RECOGNIZED_DOC_HEADERS:
            current_key = match.group(1)
            fields.setdefault(current_key, [])
            first_val = (match.group(2) or "").rstrip()
            if first_val:
                fields[current_key].append(first_val)
        elif current_key is not None:
            fields[current_key].append(raw_line.rstrip())

    return {k: _clean_doc_prose("\n".join(v)) for k, v in fields.items()}


def load_strict_trusted_roots(data_dir: Path) -> dict[str, Any]:
    """Check `%LOCALAPPDATA%\\Rook\\gh2\\trusted-roots.json` using lstat so junctions/dirs fail closed."""
    roots_path = data_dir / "trusted-roots.json"
    try:
        st = os.lstat(roots_path)
    except FileNotFoundError:
        return {"status": "missing", "path": str(roots_path), "roots": [], "error": None}
    except OSError as exc:
        return {
            "status": "malformed",
            "path": str(roots_path),
            "roots": [],
            "error": f"{type(exc).__name__}: {exc}",
        }

    reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    if not stat.S_ISREG(st.st_mode) or bool(getattr(st, "st_file_attributes", 0) & reparse_flag):
        return {
            "status": "malformed",
            "path": str(roots_path),
            "roots": [],
            "error": "trusted-roots.json exists but is not a regular file (directory, symlink, or junction refused).",
        }

    try:
        parsed = json.loads(roots_path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        return {
            "status": "malformed",
            "path": str(roots_path),
            "roots": [],
            "error": f"{type(exc).__name__}: {exc}",
        }

    raw_list = parsed.get("roots") if isinstance(parsed, dict) else parsed
    if not isinstance(raw_list, list) or not all(isinstance(r, str) for r in raw_list):
        return {
            "status": "malformed",
            "path": str(roots_path),
            "roots": [],
            "error": "trusted-roots.json must be a list of path strings or an object with a 'roots' list.",
        }
    if len(raw_list) == 0:
        return {
            "status": "empty",
            "path": str(roots_path),
            "roots": [],
            "error": "trusted-roots.json defines an empty roots list (fail-closed).",
        }
    if not all(r.strip() for r in raw_list):
        return {
            "status": "malformed",
            "path": str(roots_path),
            "roots": [],
            "error": "trusted-roots.json contains blank path entries.",
        }
    return {"status": "configured", "path": str(roots_path), "roots": list(raw_list), "error": None}


def _check_containment(target: Path, root: Path) -> bool:
    """Verify resolved target resides cleanly inside resolved root using platform containment."""
    ensure_gh2_imports()
    from rook_gh2_support.containment import is_contained  # noqa: PLC0415

    if sys.platform == "win32":
        res = is_contained(str(target), str(root))
        return bool(res.get("contained"))
    try:
        resolved_root = root.resolve(strict=True)
        resolved_target = target.resolve(strict=True)
        return resolved_target == resolved_root or resolved_target.is_relative_to(resolved_root)
    except OSError:
        return False


def discover_rhino9_corpus_root(
    explicit_dir: str | None,
    *,
    data_dir: Path,
) -> tuple[Path | None, str, dict[str, Any] | None]:
    """Resolve the local Rhino 9 GH2 directory with distinct caller/env/install rules."""
    if explicit_dir is not None:
        raw_dir = explicit_dir.strip() if isinstance(explicit_dir, str) else ""
        if not raw_dir:
            raise CorpusRootError("invalid_arguments", "rhino9_gh2_dir must be a non-empty string when provided.")

        trusted = load_strict_trusted_roots(data_dir)
        status = trusted["status"]
        if status == "malformed":
            raise CorpusRootError(
                "trusted_roots_malformed",
                f"Fail-closed: {trusted['error']} ({trusted['path']})",
            )
        if status == "empty":
            raise CorpusRootError(
                "trusted_roots_empty",
                f"Fail-closed: {trusted['error']} ({trusted['path']})",
            )
        candidate = Path(raw_dir)
        if not candidate.is_absolute():
            raise CorpusRootError("invalid_rhino9_gh2_dir", "rhino9_gh2_dir must be an absolute directory path.")
        if status == "configured":
            if not any(_check_containment(candidate, Path(r)) for r in trusted["roots"]):
                raise CorpusRootError(
                    "path_outside_trusted_roots",
                    f"rhino9_gh2_dir {raw_dir!r} is outside configured trusted-roots.json.",
                )
        if not _check_containment(candidate, candidate) or not candidate.is_dir():
            raise CorpusRootError("invalid_rhino9_gh2_dir", f"rhino9_gh2_dir does not exist or is unreadable: {raw_dir!r}")
        return Path(os.path.realpath(candidate)), "caller_override", None

    env_dir = os.environ.get("ROOK_RHINO9_GH2_DIR", "").strip()
    if env_dir:
        candidate = Path(env_dir)
        if not candidate.is_absolute() or not _check_containment(candidate, candidate) or not candidate.is_dir():
            raise CorpusRootError(
                "invalid_rhino9_gh2_dir",
                f"ROOK_RHINO9_GH2_DIR does not point to an existing readable directory: {env_dir!r}",
            )
        return Path(os.path.realpath(candidate)), "env_override", None

    default_candidate = Path(DEFAULT_RHINO9_GH2_DIR)
    if not default_candidate.is_dir() or not _check_containment(default_candidate, default_candidate):
        return None, "default_install_missing", None
    return Path(os.path.realpath(default_candidate)), "default_install", None


def iter_contained_files(
    root_dir: Path,
    *,
    subdir_parts: tuple[str, ...],
    glob_pattern: str,
    source_kind: str,
    recursive: bool = False,
) -> tuple[list[Path], list[IndexSkip]]:
    """Collect files under root_dir/subdir_parts while verifying link/junction containment."""
    target_dir = root_dir.joinpath(*subdir_parts)
    if not target_dir.is_dir():
        return [], []
    if not _check_containment(target_dir, root_dir):
        return [], [
            IndexSkip(
                source_path=str(target_dir),
                source_kind=source_kind,
                reason_code="path_escape_refused",
                detail="Corpus subdirectory resolves outside the admitted root directory.",
            )
        ]

    raw_iter = target_dir.rglob(glob_pattern) if recursive else target_dir.glob(glob_pattern)
    files: list[Path] = []
    skips: list[IndexSkip] = []
    for item in sorted(raw_iter, key=lambda p: p.as_posix().lower()):
        if not _check_containment(item, root_dir):
            skips.append(
                IndexSkip(
                    source_path=str(item),
                    source_kind=source_kind,
                    reason_code="path_escape_refused",
                    detail="File or link resolves outside the admitted root directory.",
                )
            )
            continue
        if item.is_file():
            files.append(item)
    return files, skips


@contextlib.contextmanager
def _open_contained_binary(
    path: Path,
    *,
    root_dir: Path | None = None,
) -> Iterator[Any]:
    """Open a regular file and verify lstat/fstat identity and optional root containment on the fd."""
    reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    try:
        lstat_res = os.lstat(path)
    except OSError:
        raise
    if not stat.S_ISREG(lstat_res.st_mode) or bool(getattr(lstat_res, "st_file_attributes", 0) & reparse_flag):
        raise OSError(f"Refusing non-regular file or link: {path}")
    if root_dir is not None and not _check_containment(path, root_dir):
        raise OSError(f"Path escapes admitted corpus root: {path}")

    fd = os.open(str(path), os.O_RDONLY | getattr(os, "O_BINARY", 0))
    try:
        fstat_res = os.fstat(fd)
        if not stat.S_ISREG(fstat_res.st_mode):
            raise OSError(f"Opened descriptor is not a regular file: {path}")
        if (lstat_res.st_dev and fstat_res.st_dev and fstat_res.st_dev != lstat_res.st_dev) or (
            lstat_res.st_ino and fstat_res.st_ino and fstat_res.st_ino != lstat_res.st_ino
        ):
            raise OSError(f"File identity changed during open: {path}")
        with os.fdopen(fd, "rb") as fh:
            fd = -1
            yield fh
    finally:
        if fd >= 0:
            os.close(fd)


def _read_contained_bytes(
    path: Path,
    *,
    root_dir: Path | None = None,
    max_bytes: int | None = None,
) -> bytes:
    with _open_contained_binary(path, root_dir=root_dir) as fh:
        return fh.read(max_bytes) if max_bytes is not None else fh.read()


def parse_term_file(
    path: Path,
    *,
    root_dir: Path | None = None,
    updated_at_utc: str | None = None,
) -> KnowledgeRecord:
    """Parse a Rhino 9 GH2 `.term` file using path.stem as the canonical word."""
    raw_text = _read_contained_bytes(path, root_dir=root_dir).decode("utf-8", errors="replace")
    fields = _parse_header_doc(raw_text)
    word = path.stem.strip()
    definition = fields.get("Definition", "").strip()
    term_class = fields.get("Class", "").strip()
    summary = definition.splitlines()[0].strip() if definition else word
    if len(summary) > 280:
        summary = summary[:277].rstrip() + "..."
    context_parts = [p for p in (definition, f"Class: {term_class}" if term_class else "") if p]
    tags = tuple(dict.fromkeys(t for t in ("term", term_class.lower() if term_class else "") if t))
    return KnowledgeRecord(
        item_id=f"term:{_slug_text(word)}",
        logical_note_id=None,
        source_kind="rhino9_term",
        note_type="term",
        source_priority=SOURCE_PRIORITY["rhino9_term"],
        title=word,
        summary=summary or word,
        context_text="\n\n".join(context_parts) or word,
        errors=(),
        raw={"termClass": term_class, "fileStem": word},
        content_sha256=None,
        tags=tags,
        raw_search_text=word,
        updated_at_utc=updated_at_utc or _now_utc(),
    )


def parse_spec_file(
    path: Path,
    *,
    root_dir: Path | None = None,
    updated_at_utc: str | None = None,
) -> KnowledgeRecord:
    """Parse a Rhino 9 GH2 `.spec` component documentation file."""
    raw_text = _read_contained_bytes(path, root_dir=root_dir).decode("utf-8", errors="replace")
    fields = _parse_header_doc(raw_text)
    stem = path.stem.strip()
    spec_id = fields.get("Id", "").strip()
    simple = fields.get("Simple", "").strip()
    advanced = fields.get("Advanced", "").strip()
    keywords_raw = fields.get("Keywords", "").strip()
    examples_raw = fields.get("Examples", "").strip()

    examples = [
        tok.strip()
        for tok in re.split(r"[|,]", examples_raw)
        if tok.strip()
    ]
    keywords = [
        tok.strip()
        for tok in re.split(r"[|,]", keywords_raw)
        if tok.strip()
    ]
    summary = simple.splitlines()[0].strip() if simple else stem
    if len(summary) > 280:
        summary = summary[:277].rstrip() + "..."
    context_parts = [p for p in (simple, advanced) if p]
    if examples:
        context_parts.append("Examples: " + ", ".join(examples))
    tags = tuple(dict.fromkeys([t.lower() for t in ["spec", *keywords] if t]))
    raw_tokens = " ".join([stem, spec_id, *examples, *keywords])
    return KnowledgeRecord(
        item_id=f"spec:{spec_id or _slug_text(stem)}",
        logical_note_id=None,
        source_kind="rhino9_spec",
        note_type="component",
        source_priority=SOURCE_PRIORITY["rhino9_spec"],
        title=stem,
        summary=summary or stem,
        context_text="\n\n".join(context_parts) or stem,
        errors=(),
        raw={"specId": spec_id, "examples": examples, "keywords": keywords},
        content_sha256=None,
        tags=tags,
        component_search_text=stem,
        raw_search_text=raw_tokens,
        updated_at_utc=updated_at_utc or _now_utc(),
    )


def parse_topic_file(
    path: Path,
    *,
    root_dir: Path | None = None,
    updated_at_utc: str | None = None,
) -> KnowledgeRecord:
    """Parse a Rhino 9 GH2 `.topic` conceptual guide file."""
    raw_text = _read_contained_bytes(path, root_dir=root_dir).decode("utf-8", errors="replace")
    fields = _parse_header_doc(raw_text)
    title = fields.get("Title", "").strip() or path.stem.strip()
    category = fields.get("Category", "").strip()
    simple = fields.get("Simple", "").strip()
    advanced = fields.get("Advanced", "").strip()
    keywords = [tok.strip() for tok in re.split(r"[|,]", fields.get("Keywords", "")) if tok.strip()]

    summary = simple.splitlines()[0].strip() if simple else title
    if len(summary) > 280:
        summary = summary[:277].rstrip() + "..."
    context_parts = [p for p in (f"Category: {category}" if category else "", simple, advanced) if p]
    tags = tuple(dict.fromkeys([t.lower() for t in ["topic", category, *keywords] if t]))
    return KnowledgeRecord(
        item_id=f"topic:{_slug_text(path.stem)}",
        logical_note_id=None,
        source_kind="rhino9_topic",
        note_type="topic",
        source_priority=SOURCE_PRIORITY["rhino9_topic"],
        title=title,
        summary=summary or title,
        context_text="\n\n".join(context_parts) or title,
        errors=(),
        raw={"category": category, "fileStem": path.stem},
        content_sha256=None,
        tags=tags,
        raw_search_text=f"{title} {category} {' '.join(keywords)}".strip(),
        updated_at_utc=updated_at_utc or _now_utc(),
    )


def _render_xml_element_text(elem: ET.Element | None) -> str:
    """Extract readable text from an XML doc node, expanding `<see cref=.../>` short names."""
    if elem is None:
        return ""
    parts: list[str] = []
    if elem.text:
        parts.append(elem.text)
    for child in elem:
        tag = child.tag.split("}")[-1] if isinstance(child.tag, str) else ""
        if tag in ("see", "seealso") and child.attrib.get("cref"):
            cref = child.attrib["cref"]
            sym = cref.split(":", 1)[1] if ":" in cref else cref
            sym_no_args = sym.split("(", 1)[0]
            short_name = sym_no_args.rsplit(".", 1)[-1] or sym_no_args
            parts.append(child.text.strip() if child.text and child.text.strip() else short_name)
        elif tag == "paramref" and child.attrib.get("name"):
            parts.append(child.attrib["name"])
        else:
            parts.append(_render_xml_element_text(child))
        if child.tail:
            parts.append(child.tail)
    return re.sub(r"\s+", " ", "".join(parts)).strip()


def _is_admitted_sdk_symbol(symbol: str) -> bool:
    if symbol.startswith(_EXCLUDED_XML_PREFIXES):
        return False
    return symbol.startswith(_ALLOWED_XML_PREFIXES)


def compute_xml_corpus_sha256(xml_paths: list[Path], *, root_dir: Path | None = None) -> str:
    """Compute a deterministic hash over existing XML documentation files."""
    h = hashlib.sha256()
    for path in sorted(xml_paths, key=lambda p: p.name.lower()):
        h.update(path.name.encode("utf-8"))
        h.update(b"\x00")
        with _open_contained_binary(path, root_dir=root_dir) as fh:
            for chunk in iter(lambda: fh.read(65536), b""):
                h.update(chunk)
        h.update(b"\x00")
    return h.hexdigest()


def parse_sdk_xml(
    xml_paths: list[Path],
    *,
    root_dir: Path | None = None,
    updated_at_utc: str | None = None,
) -> tuple[list[KnowledgeRecord], list[IndexSkip], str]:
    """Stream-parse scripting-relevant namespaces from Grasshopper2.xml / GrasshopperIO.xml."""
    ts = updated_at_utc or _now_utc()
    existing = [p for p in xml_paths if p.is_file()]
    if not existing:
        return [], [], ""

    try:
        combined_sha = compute_xml_corpus_sha256(existing, root_dir=root_dir)
    except OSError as exc:
        return (
            [],
            [
                IndexSkip(
                    source_path=str(existing[0]),
                    source_kind="sdk_xml",
                    reason_code="path_escape_refused" if "escape" in str(exc).lower() else "xml_read_error",
                    detail=f"{type(exc).__name__}: {exc}",
                )
            ],
            "",
        )
    records_by_id: dict[str, KnowledgeRecord] = {}
    skips: list[IndexSkip] = []

    for xml_path in sorted(existing, key=lambda p: p.name.lower()):
        try:
            with _open_contained_binary(xml_path, root_dir=root_dir) as fh:
                for _event, elem in ET.iterparse(fh, events=("end",)):
                    if elem.tag != "member":
                        continue
                    member_name = elem.attrib.get("name", "")
                    if ":" in member_name:
                        kind_prefix, symbol = member_name.split(":", 1)
                        note_type = _MEMBER_KIND_MAP.get(kind_prefix)
                        if note_type and _is_admitted_sdk_symbol(symbol):
                            summary_txt = _render_xml_element_text(elem.find("summary"))
                            returns_txt = _render_xml_element_text(elem.find("returns"))
                            param_lines = [
                                f"{p.attrib.get('name', '').strip()}: {_render_xml_element_text(p)}"
                                for p in elem.findall("param")
                                if _render_xml_element_text(p)
                            ]
                            short_symbol = symbol.split("(", 1)[0].rsplit(".", 1)[-1]
                            ns_parts = symbol.split("(", 1)[0].split(".")
                            ns_short = ".".join(ns_parts[:2]) if len(ns_parts) >= 2 else ns_parts[0]
                            context_parts = [
                                p
                                for p in (
                                    summary_txt,
                                    f"Parameters: {'; '.join(param_lines)}" if param_lines else "",
                                    f"Returns: {returns_txt}" if returns_txt else "",
                                )
                                if p
                            ]
                            item_hash = hashlib.sha1(member_name.encode("utf-8")).hexdigest()[:16]
                            item_id = f"sdk:{kind_prefix}:{short_symbol}:{item_hash}"
                            records_by_id[item_id] = KnowledgeRecord(
                                item_id=item_id,
                                logical_note_id=None,
                                source_kind="sdk_xml",
                                note_type=note_type,
                                source_priority=SOURCE_PRIORITY["sdk_xml"],
                                title=short_symbol or symbol,
                                summary=summary_txt or symbol,
                                context_text="\n".join(context_parts) or symbol,
                                errors=(),
                                raw={
                                    "memberId": member_name,
                                    "memberKind": kind_prefix,
                                    "symbol": symbol,
                                    "namespace": ns_short,
                                    "xmlFile": xml_path.name,
                                },
                                content_sha256=None,
                                tags=("sdk", note_type, ns_short.lower()),
                                raw_search_text=f"{symbol} {xml_path.name}",
                                updated_at_utc=ts,
                            )
                    elem.clear()
        except (ET.ParseError, OSError) as exc:
            skips.append(
                IndexSkip(
                    source_path=str(xml_path),
                    source_kind="sdk_xml",
                    reason_code="xml_parse_error",
                    detail=f"{type(exc).__name__}: {exc}",
                )
            )

    return list(records_by_id.values()), skips, combined_sha


def _summarize_topology_payload(payload: dict[str, Any]) -> tuple[list[tuple[str, str]], list[str], list[str], int, int]:
    component_entries: list[tuple[str, str]] = []
    component_terms: list[str] = []
    modifier_terms: list[str] = []
    object_count = 0
    wire_count = 0
    seen_entries: set[tuple[str, str]] = set()
    seen_mods: set[str] = set()

    for doc in payload.get("documents") or []:
        if not isinstance(doc, dict):
            continue
        objs = doc.get("objects") or []
        wires = doc.get("wires") or []
        object_count += len(objs)
        wire_count += len(wires)
        for obj in objs:
            if not isinstance(obj, dict):
                continue
            type_id = str(obj.get("type_id") or "").strip()
            type_name = str(obj.get("type_name") or "").strip()
            disp_name = str(obj.get("name") or "").strip()
            plugin_name = str(obj.get("plugin_name") or "").strip()
            comp_key = type_id or type_name or disp_name
            comp_name = disp_name or type_name or comp_key
            if comp_key and (comp_key, comp_name) not in seen_entries:
                seen_entries.add((comp_key, comp_name))
                component_entries.append((comp_key, comp_name))
            for tok in (type_name, disp_name, type_id, plugin_name):
                if tok:
                    component_terms.append(tok)
            for port in obj.get("ports") or []:
                if not isinstance(port, dict):
                    continue
                raw_mods = port.get("modifiers")
                if isinstance(raw_mods, dict):
                    active_mods = [
                        k
                        for k, v in raw_mods.items()
                        if v is True and k not in ("expression_text", "expression_enabled")
                    ]
                    if raw_mods.get("expression_enabled") and raw_mods.get("expression_text"):
                        active_mods.append("expression")
                    for mod_s in active_mods:
                        if mod_s not in seen_mods:
                            seen_mods.add(mod_s)
                            modifier_terms.append(mod_s)
                elif isinstance(raw_mods, list):
                    for mod in raw_mods:
                        mod_s = str(mod).strip()
                        if mod_s and mod_s not in seen_mods:
                            seen_mods.add(mod_s)
                            modifier_terms.append(mod_s)

    return component_entries, component_terms, modifier_terms, object_count, wire_count


def parse_ghz_file(
    path: Path,
    *,
    table: Any,
    limits: Any,
    source_kind: str,
    note_type: str = "example",
    root_dir: Path | None = None,
    updated_at_utc: str | None = None,
) -> tuple[KnowledgeRecord | None, IndexSkip | None]:
    """Parse one `.ghz` file using contained fd-bound reads + bounded `rook_gh2_reader.extract_topology`."""
    ensure_gh2_imports()
    import rook_gh2_reader as reader  # noqa: PLC0415

    if isinstance(limits, dict):
        inner = limits.get("limits") if isinstance(limits.get("limits"), dict) else limits
        entry = inner.get("archive_bytes")
        raw_limit = entry.get("value") if isinstance(entry, dict) else entry
    else:
        raw_limit = getattr(limits, "archive_bytes", None)
    max_read = int(raw_limit if raw_limit is not None else 64 * 1024 * 1024) + 1
    try:
        ghz_bytes = _read_contained_bytes(path, root_dir=root_dir, max_bytes=max_read)
        raw_bytes = reader.extract_topology(ghz_bytes, table, limits)
        payload = json.loads(raw_bytes.decode("utf-8"))
    except reader.Refusal as exc:
        return None, IndexSkip(
            source_path=str(path),
            source_kind=source_kind,
            reason_code=str(getattr(exc, "code", "refusal")),
            detail=str(exc),
        )
    except (OSError, ValueError) as exc:
        return None, IndexSkip(
            source_path=str(path),
            source_kind=source_kind,
            reason_code="topology_read_error",
            detail=f"{type(exc).__name__}: {exc}",
        )

    component_entries, component_terms, modifier_terms, object_count, wire_count = _summarize_topology_payload(payload)
    archive_meta = payload.get("archive") if isinstance(payload.get("archive"), dict) else {}
    file_sha256 = archive_meta.get("sha256") or payload.get("file_sha256")
    stem = path.stem.strip()
    unique_names = list(dict.fromkeys(name for _, name in component_entries))
    sample_names = ", ".join(unique_names[:10])
    mod_note = f" Modifiers: {', '.join(modifier_terms)}." if modifier_terms else ""
    summary = (
        f"GH2 definition '{stem}' ({object_count} objects, {wire_count} wires)"
        + (f": {sample_names}." if sample_names else ".")
        + mod_note
    )
    prefix = "curriculum" if source_kind == "curriculum_ghz" else "ghz_ex"
    return (
        KnowledgeRecord(
            item_id=f"{prefix}:{_slug_text(stem)}",
            logical_note_id=None,
            source_kind=source_kind,
            note_type=note_type,
            source_priority=SOURCE_PRIORITY[source_kind],
            title=stem,
            summary=summary,
            context_text=summary,
            errors=(),
            raw={
                "fileName": path.name,
                "objectCount": object_count,
                "wireCount": wire_count,
                "components": [{"key": k, "name": n} for k, n in component_entries],
                "modifiers": modifier_terms,
                "fileSha256": file_sha256,
            },
            content_sha256=file_sha256,
            tags=tuple(dict.fromkeys(["ghz", source_kind, *[m.lower() for m in modifier_terms]])),
            component_entries=tuple(component_entries),
            component_search_text=" ".join(dict.fromkeys([*component_terms, *modifier_terms])),
            raw_search_text=stem,
            updated_at_utc=updated_at_utc or _now_utc(),
        ),
        None,
    )


def load_rhino9_xml_files(root_dir: Path) -> list[Path]:
    """Locate Grasshopper2.xml and GrasshopperIO.xml under net8.0 (fallback net48)."""
    candidates: list[Path] = []
    for sub in ("net8.0", "net48"):
        sub_dir = root_dir / sub
        if not sub_dir.is_dir() or not _check_containment(sub_dir, root_dir):
            continue
        found = []
        for xml_name in ("Grasshopper2.xml", "GrasshopperIO.xml"):
            p = sub_dir / xml_name
            if p.is_file() and _check_containment(p, root_dir):
                found.append(p)
        if found:
            candidates = found
            break
    return candidates


def parse_installed_rhino9_corpus(
    root_dir: Path,
    *,
    include_examples: bool,
    include_sdk_xml: bool,
    existing_xml_sha256: str | None = None,
    sdk_xml_already_indexed: bool = False,
    force_rebuild: bool = False,
) -> dict[str, Any]:
    """Parse local Rhino 9 GH2 `.spec`, `.term`, `.topic`, `.ghz`, and optional XML files."""
    now = _now_utc()
    all_records: list[KnowledgeRecord] = []
    skips: list[IndexSkip] = []
    source_counts: dict[str, int] = {}

    for kind, pattern, fn in (
        ("rhino9_spec", "*.spec", parse_spec_file),
        ("rhino9_term", "*.term", parse_term_file),
        ("rhino9_topic", "*.topic", parse_topic_file),
    ):
        files, dir_skips = iter_contained_files(
            root_dir,
            subdir_parts=("Documentation", "English"),
            glob_pattern=pattern,
            source_kind=kind,
            recursive=True,
        )
        skips.extend(dir_skips)
        cnt = 0
        for f in files:
            try:
                all_records.append(fn(f, root_dir=root_dir, updated_at_utc=now))
                cnt += 1
            except OSError as exc:
                skips.append(
                    IndexSkip(
                        source_path=str(f),
                        source_kind=kind,
                        reason_code="doc_read_error",
                        detail=f"{type(exc).__name__}: {exc}",
                    )
                )
        source_counts[kind] = cnt

    if include_examples:
        table, limits, *_ = load_contracts()
        ghz_files, dir_skips = iter_contained_files(
            root_dir,
            subdir_parts=("Documentation", "English", "Example Files"),
            glob_pattern="*.ghz",
            source_kind="rhino9_example_ghz",
            recursive=False,
        )
        skips.extend(dir_skips)
        ex_cnt = 0
        for ghz in ghz_files:
            rec, skip = parse_ghz_file(
                ghz,
                table=table,
                limits=limits,
                source_kind="rhino9_example_ghz",
                note_type="example",
                root_dir=root_dir,
                updated_at_utc=now,
            )
            if rec is not None:
                all_records.append(rec)
                ex_cnt += 1
            elif skip is not None:
                skips.append(skip)
        source_counts["rhino9_example_ghz"] = ex_cnt

    xml_files: list[Path] = []
    xml_sha = ""
    sdk_reparsed = False
    if include_sdk_xml:
        xml_files = load_rhino9_xml_files(root_dir)
        try:
            xml_sha = compute_xml_corpus_sha256(xml_files, root_dir=root_dir) if xml_files else ""
        except OSError as exc:
            skips.append(
                IndexSkip(
                    source_path=str(xml_files[0]),
                    source_kind="sdk_xml",
                    reason_code="xml_read_error",
                    detail=f"{type(exc).__name__}: {exc}",
                )
            )
            xml_files = []
            xml_sha = ""
        if xml_files and (force_rebuild or not sdk_xml_already_indexed or xml_sha != (existing_xml_sha256 or "")):
            sdk_records, sdk_skips, xml_sha = parse_sdk_xml(xml_files, root_dir=root_dir, updated_at_utc=now)
            all_records.extend(sdk_records)
            skips.extend(sdk_skips)
            source_counts["sdk_xml"] = len(sdk_records)
            sdk_reparsed = True

    docs_dir = root_dir / "Documentation" / "English"
    docs_dir_present = docs_dir.is_dir() and _check_containment(docs_dir, root_dir)
    examples_dir = docs_dir / "Example Files"
    examples_dir_present = examples_dir.is_dir() and _check_containment(examples_dir, root_dir)

    return {
        "records": all_records,
        "skips": skips,
        "counts": source_counts,
        "xml_files": xml_files,
        "xml_sha256": xml_sha,
        "sdk_reparsed": sdk_reparsed,
        "docs_dir_present": docs_dir_present,
        "examples_dir_present": examples_dir_present,
    }
