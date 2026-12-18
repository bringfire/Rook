"""Project `.rook/conventions.yaml` loader and AEC taxonomy builder for intake."""

from __future__ import annotations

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


def _minimal_yaml_fallback(text: str) -> tuple[dict[str, Any], list[str]]:
    """Minimal safe subset YAML loader when PyYAML is absent; warns loudly on unsupported forms."""
    warnings: list[str] = ["PyYAML unavailable; parsed .rook/conventions.yaml with minimal stdlib fallback."]
    root: dict[str, Any] = {}
    # Stack tuple: (indent, container, parent_dict, parent_key)
    stack: list[tuple[int, Any, dict[str, Any] | None, str | None]] = [(-1, root, None, None)]

    for raw_line in text.splitlines():
        no_comment = raw_line.split("#", 1)[0].rstrip()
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

            val = stripped[2:].strip().strip('"').strip("'")
            if isinstance(parent, list):
                if ":" in val and not val.endswith(":"):
                    k, v = val.split(":", 1)
                    d: dict[str, Any] = {k.strip().strip('"').strip("'"): v.strip().strip('"').strip("'")}
                    parent.append(d)
                    stack.append((indent, d, None, None))
                else:
                    parent.append(val)
            continue

        while len(stack) > 1 and indent <= stack[-1][0]:
            stack.pop()
        parent = stack[-1][1]
        if ":" in stripped and isinstance(parent, dict):
            key, rest = stripped.split(":", 1)
            key_c = key.strip().strip('"').strip("'")
            rest_c = rest.strip()
            if not rest_c:
                nxt: dict[str, Any] = {}
                parent[key_c] = nxt
                stack.append((indent, nxt, parent, key_c))
            else:
                parent[key_c] = rest_c.strip('"').strip("'")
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
    )
