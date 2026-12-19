"""Project `.rook/conventions.yaml` loader and AEC taxonomy builder for intake."""

from __future__ import annotations

import fnmatch
import logging
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Mapping

from rook.speckle.paths import SpecklePathError, assert_contained_path

logger = logging.getLogger(__name__)

_DEFAULT_SUBSYSTEMS: dict[str, str] = {
    "PrimaryStructure": "Columns, main structural beams, glulam arches, trusses, cores, slabs",
    "EnvelopeCladding": "Curtain wall panels, louvers, fins, glazing, fascia, roofing membranes",
    "SecondaryFraming": "Purlins, outrigger brackets, transoms, tie rods, secondary steel",
    "CirculationAndSite": "Stairs, ramps, guardrails, site landscape, paving, retaining walls",
    "MEPAndCoordination": "Ducts, pipes, equipment pads, Revit/DWG imported coordination references",
    "EntourageAndUtility": "Furniture, planting, vehicles, entourage, temporary reference guides",
    "UNCLASSIFIED": "Cannot determine subsystem confidently without human review",
}

_DEFAULT_ROLES: dict[str, str] = {
    "Column": "Vertical load-bearing post, strut, or Y-column support",
    "Beam": "Horizontal or sloped structural spanning girder, purlin, or diagrid beam",
    "VaultRib": "Curved arched timber/steel rib spanning arrival or hall zones",
    "SlabOrFloor": "Horizontal deck, floor plate, or concrete slab",
    "WallOrCore": "Vertical planar enclosure, shear wall, or core partition",
    "GlazingPanel": "Skylight or curtain-wall triple IGU glazing pane",
    "SolarLouverOrFin": "Slender repeated exterior shading blade or vertical sun fin",
    "BracketOrConnection": "Short structural steel standoff outrigger, pin-base, or splice plate",
    "TensionTieOrBrace": "Slender diagonal rod, X-brace, or cable tension member",
    "StairOrRail": "Stepped stair run, ramp, or guardrail assembly",
    "ReferenceOrUtility": "Clipping plane, grid datum, or helper reference geometry",
    "UNCLASSIFIED": "Role is ambiguous or custom; hold for human confirmation",
}

_DEFAULT_MATERIALS: dict[str, str] = {
    "Glulam_Timber": "Engineered glulam or treated architectural timber member",
    "StructuralSteel": "Hot-rolled, welded, or galvanized S355 steel framing or connection",
    "Aluminum_Finish": "Extruded or powder-coated aluminum mullion, cap, or fascia",
    "ArchitecturalGlass": "Low-iron glazing or skylight IGU panel",
    "CastConcrete": "Cast-in-place or precast concrete wall, slab, or plinth",
    "ArchitecturalStone": "Dimension stone, masonry, or cladding panel",
    "UNCLASSIFIED": "Material intent cannot be inferred without manual input",
}

_DEFAULT_CATEGORIES: dict[str, str] = {
    "StructuralFraming": "Primary or secondary spanning beams, columns, ribs, and bracing",
    "StructuralConnections": "Pin bases, ledgers, splice brackets, and outrigger standoffs",
    "CurtainPanels": "Facade glazing panels, louvers, fins, and exterior rainscreen cladding",
    "FloorsAndRoofs": "Structural slabs, roof decks, and soffits",
    "Walls": "Interior or exterior vertical wall assemblies",
    "EntourageAndSite": "Site context, landscaping, and furniture",
    "UNCLASSIFIED": "BIM category unclear",
}


_MAX_LAYER_HINTS = 256
_MAX_LAYER_HINT_PATTERN_LEN = 128
_MAX_LAYER_HINT_MEANING_LEN = 200
_CONTROL_CHARS_RE = re.compile(r"[\x00-\x1f\x7f]+")
_BRACKET_GROUP_RE = re.compile(r"\[[^\]]*\]")


def _glob_literal_len(pattern: str) -> int:
    """Count literal (non-wildcard) characters; `[...]` groups count as 0 literal chars."""
    stripped = _BRACKET_GROUP_RE.sub("", pattern)
    return sum(1 for ch in stripped if ch not in ("*", "?"))


@dataclass(frozen=True, slots=True)
class ProjectTaxonomy:
    """Resolved taxonomy options + criteria descriptions for `rook_classify_and_tag`."""

    source_path: str | None
    source_name: str
    units_hint: str | None
    subsystems: dict[str, str] = field(default_factory=lambda: dict(_DEFAULT_SUBSYSTEMS))
    roles: dict[str, str] = field(default_factory=lambda: dict(_DEFAULT_ROLES))
    material_intents: dict[str, str] = field(default_factory=lambda: dict(_DEFAULT_MATERIALS))
    categories: dict[str, str] = field(default_factory=lambda: dict(_DEFAULT_CATEGORIES))
    warnings: tuple[str, ...] = ()
    role_defaults: dict[str, dict[str, str]] = field(default_factory=dict)
    layer_hints: dict[str, dict[str, str]] = field(default_factory=dict)

    def resolve_layer_hint(self, layer_path: str) -> dict[str, str] | None:
        """Resolve advisory layer hint: exact full path > exact leaf > longest-literal glob."""
        if not self.layer_hints:
            return None
        raw = str(layer_path or "").strip()
        if not raw:
            return None
        full_cf = raw.casefold()
        leaf_cf = raw.split("::")[-1].strip().casefold()

        exact_full = self.layer_hints.get(full_cf)
        if exact_full is not None:
            return dict(exact_full)
        exact_leaf = self.layer_hints.get(leaf_cf)
        if exact_leaf is not None:
            return dict(exact_leaf)

        best_key: tuple[int, int, str] | None = None
        best_val: dict[str, str] | None = None
        for pat_cf, val in self.layer_hints.items():
            if not any(ch in pat_cf for ch in ("*", "?", "[")):
                continue
            if fnmatch.fnmatchcase(full_cf, pat_cf) or fnmatch.fnmatchcase(leaf_cf, pat_cf):
                rank = (-_glob_literal_len(pat_cf), -len(pat_cf), pat_cf)
                if best_key is None or rank < best_key:
                    best_key = rank
                    best_val = val
        return dict(best_val) if best_val is not None else None

    @property
    def subsystem_options(self) -> tuple[str, ...]:
        return _ensure_unclassified(self.subsystems)

    @property
    def role_options(self) -> tuple[str, ...]:
        return _ensure_unclassified(self.roles)

    @property
    def material_options(self) -> tuple[str, ...]:
        return _ensure_unclassified(self.material_intents)

    @property
    def category_options(self) -> tuple[str, ...]:
        return _ensure_unclassified(self.categories)


def _ensure_unclassified(mapping: Mapping[str, str]) -> tuple[str, ...]:
    opts = [k for k in mapping.keys() if k != "UNCLASSIFIED"]
    opts.append("UNCLASSIFIED")
    return tuple(opts)


def _unescape_double_quoted(inner: str) -> str:
    """Decode common YAML double-quoted escapes (`\\\\`, `\\\"`, `\\n`, `\\r`, `\\t`)."""
    out: list[str] = []
    i = 0
    n = len(inner)
    esc_map = {"\\": "\\", '"': '"', "n": "\n", "r": "\r", "t": "\t"}
    while i < n:
        ch = inner[i]
        if ch == "\\" and i + 1 < n and inner[i + 1] in esc_map:
            out.append(esc_map[inner[i + 1]])
            i += 2
            continue
        out.append(ch)
        i += 1
    return "".join(out)


def _strip_yaml_comment(line: str) -> str:
    """Strip `#` comments only outside quotes and when at start-of-line or after whitespace."""
    in_quote: str | None = None
    escaped = False
    for idx, ch in enumerate(line):
        if escaped:
            escaped = False
            continue
        if in_quote == '"' and ch == "\\":
            escaped = True
            continue
        if in_quote is not None:
            if ch == in_quote:
                in_quote = None
            continue
        if ch in ('"', "'"):
            in_quote = ch
        elif ch == "#" and (idx == 0 or line[idx - 1].isspace()):
            return line[:idx].rstrip()
    return line.rstrip()


def _split_yaml_mapping_line(stripped: str) -> tuple[str, str] | None:
    """Split `key: rest` respecting quoted keys and unquoted Rhino `::` layer paths."""
    if not stripped:
        return None
    if stripped[0] in ('"', "'"):
        q = stripped[0]
        i = 1
        while i < len(stripped):
            if q == '"' and stripped[i] == "\\" and i + 1 < len(stripped):
                i += 2
                continue
            if stripped[i] == q:
                raw_key = stripped[1:i]
                key_c = _unescape_double_quoted(raw_key) if q == '"' else raw_key.replace("''", "'")
                after = stripped[i + 1 :]
                if after.startswith(":") and (len(after) == 1 or after[1].isspace()):
                    return key_c, after[1:].strip()
                return None
            i += 1
        return None
    m = re.search(r":(?:\s|$)", stripped)
    if m is not None:
        key = stripped[: m.start()].strip()
        rest = stripped[m.end() :].strip()
        return key, rest
    return None


def _unquote_yaml_scalar(val: str) -> str:
    s = val.strip()
    if len(s) >= 2 and s[0] == s[-1] and s[0] in ('"', "'"):
        inner = s[1:-1]
        if s[0] == '"':
            return _unescape_double_quoted(inner)
        return inner.replace("''", "'")
    return s


def _minimal_yaml_fallback(text: str) -> tuple[dict[str, Any], list[str]]:
    """Minimal safe subset YAML loader (block YAML only) when PyYAML is absent; warns loudly."""
    warnings: list[str] = ["PyYAML unavailable; parsed .rook/conventions.yaml with minimal stdlib fallback."]
    root: dict[str, Any] = {}
    # Stack tuple: (indent, container, parent_dict, parent_key)
    stack: list[tuple[int, Any, dict[str, Any] | None, str | None]] = [(-1, root, None, None)]

    for raw_line in text.splitlines():
        no_comment = _strip_yaml_comment(raw_line)
        if not no_comment.strip():
            continue
        indent = len(no_comment) - len(no_comment.lstrip(" "))
        stripped = no_comment.strip()
        if stripped.endswith((">", "|")):
            warnings.append(f"Block scalar line skipped in stdlib YAML fallback: {stripped!r}")
            continue

        if stripped.startswith("- "):
            while len(stack) > 1 and (
                indent < stack[-1][0]
                or (
                    indent == stack[-1][0]
                    and isinstance(stack[-1][1], dict)
                    and len(stack[-1][1]) > 0
                )
            ):
                stack.pop()
            top_indent, parent, p_dict, p_key = stack[-1]
            if isinstance(parent, dict) and not parent and p_dict is not None and p_key is not None:
                upgraded: list[Any] = []
                p_dict[p_key] = upgraded
                stack[-1] = (top_indent, upgraded, p_dict, p_key)
                parent = upgraded

            item_text = stripped[2:].strip()
            if isinstance(parent, list):
                kv = _split_yaml_mapping_line(item_text)
                if kv is not None and not item_text.endswith(":"):
                    d: dict[str, Any] = {kv[0]: _unquote_yaml_scalar(kv[1])}
                    parent.append(d)
                    stack.append((indent, d, None, None))
                else:
                    parent.append(_unquote_yaml_scalar(item_text))
            continue

        while len(stack) > 1 and indent <= stack[-1][0]:
            stack.pop()
        parent = stack[-1][1]
        kv = _split_yaml_mapping_line(stripped)
        if kv is not None and isinstance(parent, dict):
            key_c, rest_c = kv
            if not rest_c:
                nxt: dict[str, Any] = {}
                parent[key_c] = nxt
                stack.append((indent, nxt, parent, key_c))
            else:
                parent[key_c] = _unquote_yaml_scalar(rest_c)
    return root, warnings


def _load_yaml_dict(text: str) -> tuple[dict[str, Any], list[str]]:
    try:
        import yaml  # type: ignore[import-untyped]

        parsed = yaml.safe_load(text)
        if parsed is None:
            return {}, []
        if not isinstance(parsed, Mapping):
            return {}, ["conventions.yaml root is not a YAML mapping; using default taxonomy."]
        return dict(parsed), []
    except ImportError:
        return _minimal_yaml_fallback(text)


def _normalize_taxonomy_map(
    raw: Any,
    fallback: Mapping[str, str],
) -> dict[str, str]:
    out: dict[str, str] = {}
    if isinstance(raw, Mapping):
        for k, v in raw.items():
            ks = str(k or "").strip()
            if ks:
                out[ks] = str(v or ks).strip()
    elif isinstance(raw, list):
        for item in raw:
            if isinstance(item, str) and item.strip():
                ks = item.strip()
                out[ks] = ks
            elif isinstance(item, Mapping) and item.get("name"):
                ks = str(item["name"]).strip()
                out[ks] = str(item.get("description") or ks).strip()
    if not out:
        out = dict(fallback)
    out.setdefault("UNCLASSIFIED", fallback.get("UNCLASSIFIED", "Unclassified geometry"))
    return out


def _normalize_role_defaults(
    raw: Any,
    valid_roles: Mapping[str, str],
    valid_categories: Mapping[str, str],
    valid_materials: Mapping[str, str],
) -> tuple[dict[str, dict[str, str]], list[str]]:
    """Parse optional `taxonomy.role_defaults` (`role -> {category?, material_intent?}`)."""
    if not isinstance(raw, Mapping):
        return {}, []
    out: dict[str, dict[str, str]] = {}
    warnings: list[str] = []
    for raw_role, raw_spec in raw.items():
        role_key = str(raw_role or "").strip()
        if not role_key or not isinstance(raw_spec, Mapping):
            continue
        if role_key not in valid_roles:
            warnings.append(f"role_defaults references unknown role {role_key!r}.")
        entry: dict[str, str] = {}
        cat_val = str(raw_spec.get("category") or "").strip()
        if cat_val:
            if cat_val not in valid_categories:
                warnings.append(
                    f"role_defaults[{role_key!r}].category references unknown category {cat_val!r}."
                )
            entry["category"] = cat_val
        mat_val = str(raw_spec.get("material_intent") or "").strip()
        if mat_val:
            if mat_val not in valid_materials:
                warnings.append(
                    f"role_defaults[{role_key!r}].material_intent references unknown material {mat_val!r}."
                )
            entry["material_intent"] = mat_val
        if entry:
            out[role_key] = entry
    return out, warnings


def _normalize_layer_hints(
    raw: Any,
    valid_roles: Mapping[str, str],
    valid_subsystems: Mapping[str, str],
) -> tuple[dict[str, dict[str, str]], list[str]]:
    """Parse optional `taxonomy.layer_hints` (`pattern -> str | {meaning, role_hint?, subsystem_hint?}`)."""
    if raw is None:
        return {}, []
    if not isinstance(raw, Mapping):
        return {}, ["taxonomy.layer_hints must be a YAML mapping; ignored."]
    out: dict[str, dict[str, str]] = {}
    warnings: list[str] = []
    for raw_pat, raw_spec in raw.items():
        if len(out) >= _MAX_LAYER_HINTS:
            warnings.append(f"taxonomy.layer_hints exceeded cap of {_MAX_LAYER_HINTS}; remaining entries ignored.")
            break
        if not isinstance(raw_pat, str):
            warnings.append(f"layer_hints ignored non-string pattern {raw_pat!r}.")
            continue
        pat = raw_pat.strip()
        if not pat:
            warnings.append("layer_hints ignored empty pattern.")
            continue
        if len(pat) > _MAX_LAYER_HINT_PATTERN_LEN:
            warnings.append(f"layer_hints ignored oversized pattern ({len(pat)} > {_MAX_LAYER_HINT_PATTERN_LEN}).")
            continue
        pat_cf = pat.casefold()
        if pat_cf in out:
            warnings.append(f"layer_hints ignored duplicate case-folded pattern {pat!r}.")
            continue

        if isinstance(raw_spec, str):
            raw_meaning: Any = raw_spec
            role_hint_raw: Any = None
            sub_hint_raw: Any = None
        elif isinstance(raw_spec, Mapping):
            raw_meaning = raw_spec.get("meaning")
            role_hint_raw = raw_spec.get("role_hint")
            sub_hint_raw = raw_spec.get("subsystem_hint")
        else:
            warnings.append(f"layer_hints[{pat!r}] must be a string or mapping; ignored.")
            continue

        if not isinstance(raw_meaning, str):
            warnings.append(f"layer_hints[{pat!r}].meaning must be a non-empty string; ignored.")
            continue
        meaning = _CONTROL_CHARS_RE.sub(" ", raw_meaning).strip()
        if not meaning:
            warnings.append(f"layer_hints[{pat!r}].meaning is empty; ignored.")
            continue
        if len(meaning) > _MAX_LAYER_HINT_MEANING_LEN:
            meaning = meaning[:_MAX_LAYER_HINT_MEANING_LEN].rstrip()
            warnings.append(f"layer_hints[{pat!r}].meaning truncated to {_MAX_LAYER_HINT_MEANING_LEN} chars.")

        entry: dict[str, str] = {"meaning": meaning}
        if role_hint_raw is not None:
            if isinstance(role_hint_raw, str) and role_hint_raw.strip() in valid_roles:
                entry["role_hint"] = role_hint_raw.strip()
            else:
                warnings.append(f"layer_hints[{pat!r}].role_hint references unknown role {role_hint_raw!r}; dropped.")
        if sub_hint_raw is not None:
            if isinstance(sub_hint_raw, str) and sub_hint_raw.strip() in valid_subsystems:
                entry["subsystem_hint"] = sub_hint_raw.strip()
            else:
                warnings.append(
                    f"layer_hints[{pat!r}].subsystem_hint references unknown subsystem {sub_hint_raw!r}; dropped."
                )
        out[pat_cf] = entry
    return out, warnings


def resolve_conventions_path(
    *,
    conventions_path: str | None = None,
    project_root: str | None = None,
    document_path: str | None = None,
) -> Path | None:
    """Resolve `.rook/conventions.yaml` with strict `assert_contained_path` traversal guards."""
    if conventions_path:
        cand = Path(conventions_path)
        anchor: Path | None = None
        if project_root:
            anchor = Path(project_root).resolve()
        elif document_path:
            dp = Path(document_path)
            doc_dir = dp.parent if dp.suffix else dp
            if doc_dir.exists():
                anchor = doc_dir.resolve()
        if anchor is None:
            raise SpecklePathError(
                "Explicit conventions_path requires project_root or a saved document_path anchor."
            )
        contained = assert_contained_path(cand, anchor)
        return contained if contained.is_file() else None

    anchors: list[Path] = []
    if project_root:
        anchors.append(Path(project_root))
    if document_path:
        p = Path(document_path)
        anchors.append(p.parent if p.suffix else p)
        if len(p.parents) >= 2:
            anchors.append(p.parents[1])

    for anc in anchors:
        if not anc.exists():
            continue
        anc_res = anc.resolve()
        target = assert_contained_path(anc_res / ".rook" / "conventions.yaml", anc_res)
        if target.is_file():
            return target
    return None


def load_project_conventions(
    *,
    conventions_path: str | None = None,
    project_root: str | None = None,
    document_path: str | None = None,
) -> ProjectTaxonomy:
    """Load `.rook/conventions.yaml` (standard schema + optional `taxonomy:`) or AEC defaults."""
    resolved = resolve_conventions_path(
        conventions_path=conventions_path,
        project_root=project_root,
        document_path=document_path,
    )
    if resolved is None:
        return ProjectTaxonomy(
            source_path=None,
            source_name="Rook Default AEC Taxonomy",
            units_hint=None,
            warnings=(),
        )

    raw_text = resolved.read_text(encoding="utf-8")
    doc, warnings = _load_yaml_dict(raw_text)
    source_name = str(doc.get("name") or resolved.name)
    doc_section = doc.get("document") if isinstance(doc.get("document"), Mapping) else {}
    units_hint = str(doc_section.get("units")) if doc_section.get("units") else None

    tax = doc.get("taxonomy") if isinstance(doc.get("taxonomy"), Mapping) else {}
    subsystems = _normalize_taxonomy_map(tax.get("subsystems"), _DEFAULT_SUBSYSTEMS) if tax.get("subsystems") else dict(_DEFAULT_SUBSYSTEMS)
    roles = _normalize_taxonomy_map(tax.get("roles"), _DEFAULT_ROLES) if tax.get("roles") else dict(_DEFAULT_ROLES)
    categories = _normalize_taxonomy_map(tax.get("categories"), _DEFAULT_CATEGORIES) if tax.get("categories") else dict(_DEFAULT_CATEGORIES)

    if tax.get("material_intents") or tax.get("materials"):
        materials = _normalize_taxonomy_map(
            tax.get("material_intents") or tax.get("materials"),
            _DEFAULT_MATERIALS,
        )
    else:
        # Synthesize material_intent choices from standard `.rook/conventions.schema.yaml` `categories[].material_layers`
        derived_mats: dict[str, str] = {}
        cats = doc.get("categories")
        if isinstance(cats, list):
            for cat in cats:
                if not isinstance(cat, Mapping):
                    continue
                if str(cat.get("role") or "").strip().lower() == "materials" and isinstance(
                    cat.get("material_layers"), list
                ):
                    for layer_name in cat["material_layers"]:
                        ls = str(layer_name or "").strip()
                        if ls:
                            clean = re.sub(r"^[A-Z]-", "", ls).strip() or ls
                            derived_mats[ls] = f"Material layer {ls} ({clean.lower()}) under {cat.get('name', 'materials')}"
        if derived_mats:
            derived_mats["UNCLASSIFIED"] = _DEFAULT_MATERIALS["UNCLASSIFIED"]
            materials = derived_mats
        else:
            materials = dict(_DEFAULT_MATERIALS)

    role_defaults, role_default_warnings = _normalize_role_defaults(
        tax.get("role_defaults"),
        roles,
        categories,
        materials,
    )
    warnings.extend(role_default_warnings)

    layer_hints, layer_hint_warnings = _normalize_layer_hints(
        tax.get("layer_hints"),
        roles,
        subsystems,
    )
    warnings.extend(layer_hint_warnings)

    return ProjectTaxonomy(
        source_path=str(resolved),
        source_name=source_name,
        units_hint=units_hint,
        subsystems=subsystems,
        roles=roles,
        material_intents=materials,
        categories=categories,
        warnings=tuple(warnings),
        role_defaults=role_defaults,
        layer_hints=layer_hints,
    )
