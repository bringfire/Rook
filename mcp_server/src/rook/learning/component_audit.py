"""Component deprecation audit — cross-references GH ComponentServer with our catalog.

Usage:
    python -m rook.learning.component_audit [--port PORT] [--output audit_report.json]

Port is auto-discovered from %TEMP%/rook/ discovery files. Use --port to override.

Calls /gh/library?audit=true to get obsolete/hidden components
from the live GH instance, then cross-references with our tiered_knowledge.json
and component notes to identify deprecated components in our catalog.

--update brings the notes in line in both directions: it deprecates notes for
obsolete or hidden components, and restores notes that are marked deprecated
although the component is usable. Notes for components Grasshopper does not
know (plugin not loaded), and notes deprecated for a reason this audit did not
write, are left alone.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path

import httpx
from ..bridge import NATIVE_CLIENT_HEADERS

from ..bridge import get_rhino_host
from ..runtime_paths import resolve_readable_knowledge_path, resolve_writable_knowledge_path

TIERED_PATH = resolve_readable_knowledge_path("gh", "tiered_knowledge.json")
NOTES_DIR = resolve_readable_knowledge_path("gh", "notes")
NOTES_WRITE_DIR = resolve_writable_knowledge_path("gh", "notes")

HIDDEN_EXPOSURE = -1  # GH_Exposure.hidden

DEPRECATION_FIELDS = (
    "deprecated",
    "deprecated_reason",
    "deprecated_by",
    "deprecated_replacement_name",
)

# Words this audit writes, or wrote in earlier versions (which stored the
# toolbar label, e.g. "tertiary|quarantine"). Any other reason was set by hand.
AUDIT_REASON_WORDS = frozenset({
    "obsolete", "hidden", "unknown", "none", "quarantine", "obscure",
    "primary", "secondary", "tertiary", "quarternary",
    "quinary", "senary", "septenary", "octonary",
})


def _resolve_base_url(port: int | None = None) -> str:
    """Return base URL from explicit port or discovery."""
    if port:
        return f"http://127.0.0.1:{port}"
    url = get_rhino_host()
    if url is None:
        raise RuntimeError(
            "No Rhino instance discovered. "
            "Ensure Rhino is running with RookNative loaded, or use --port."
        )
    return url


def fetch_audit(port: int | None = None) -> dict:
    """Call /gh/library?audit=true and return deprecated components."""
    base = _resolve_base_url(port)
    resp = httpx.get(
        f"{base}/gh/library",
        params={"audit": "true"},
        timeout=60.0, headers=NATIVE_CLIENT_HEADERS
    )
    resp.raise_for_status()
    result = resp.json()
    if not result.get("success"):
        raise RuntimeError(f"Audit call failed: {result.get('data')}")
    return result["data"]


def fetch_all_components(port: int | None = None) -> list[dict]:
    """Fetch all non-deprecated components for replacement matching."""
    base = _resolve_base_url(port)
    resp = httpx.get(
        f"{base}/gh/library",
        params={"limit": "10000"},
        timeout=60.0, headers=NATIVE_CLIENT_HEADERS
    )
    resp.raise_for_status()
    result = resp.json()
    if not result.get("success"):
        raise RuntimeError(f"Component list call failed: {result.get('data')}")
    return result["data"]["components"]


def _guid(comp: dict) -> str:
    return (comp.get("guid") or "").lower()


def _is_unusable(comp: dict) -> bool:
    """True for obsolete or hidden components.

    Checked here as well as in the plug-in: versions up to 1.9.2 also list
    visible third- and fourth-row components as deprecated.
    """
    return bool(comp.get("obsolete")) or comp.get("exposure") == HIDDEN_EXPOSURE


def _find_replacement(comp: dict, same_name: list[dict]) -> dict | None:
    """Pick the usable successor of an unusable component, or None if unclear.

    A shared name is not enough: "Volume" is a measurement in Surface and a
    goal in Kangaroo2. The successor must be on the same tab, and the only
    candidate there or the only one on the same panel.
    """
    same_tab = [c for c in same_name if c.get("category") == comp.get("category")]
    if len(same_tab) > 1:
        same_tab = [c for c in same_tab if c.get("subCategory") == comp.get("subCategory")]
    return same_tab[0] if len(same_tab) == 1 else None


def load_catalog_guids() -> dict[str, dict]:
    """Load our tiered knowledge and return a GUID -> entry map."""
    if not TIERED_PATH.exists():
        print(f"Warning: {TIERED_PATH} not found")
        return {}

    with open(TIERED_PATH, "r", encoding="utf-8") as f:
        tiered = json.load(f)

    # Components are nested under the "components" key,
    # and the GUID is the dictionary key (not a field in the entry).
    components = tiered.get("components", {})
    guid_map: dict[str, dict] = {}
    for guid, entry in components.items():
        guid_map[guid.lower()] = {"name": entry.get("name", ""), **entry}
    return guid_map


def build_note_guid_index() -> dict[str, Path]:
    """Build GUID -> note file path index by scanning all comp_ note files.

    Note file names (e.g. comp_00671de7.json) are NOT derived from component
    GUIDs — the GUID is stored inside the file at type_data.guid.
    """
    guid_to_path: dict[str, Path] = {}
    for note_path in NOTES_DIR.glob("comp_*.json"):
        try:
            with open(note_path, "r", encoding="utf-8") as f:
                note = json.load(f)
            td_guid = note.get("type_data", {}).get("guid", "").lower()
            if td_guid:
                guid_to_path[td_guid] = note_path
        except Exception:
            continue
    return guid_to_path


def _load_note(path: Path) -> dict:
    with open(path, "r", encoding="utf-8") as f:
        return json.load(f)


def _is_audit_deprecation(note: dict) -> bool:
    """True if this audit may change the note's deprecation."""
    reason = note.get("deprecated_reason")
    return not reason or set(reason.split("|")) <= AUDIT_REASON_WORDS


def run_audit(port: int | None = None) -> dict:
    """Run the full audit and return a structured report."""
    base = _resolve_base_url(port)
    print(f"Fetching component audit from {base}...")
    audit_data = fetch_audit(port)

    gh_deprecated_by_guid = {
        _guid(c): c for c in audit_data["components"] if _guid(c) and _is_unusable(c)
    }
    total = audit_data.get("totalScanned", 0)
    obsolete_count = sum(bool(c.get("obsolete")) for c in gh_deprecated_by_guid.values())
    hidden_count = sum(c.get("exposure") == HIDDEN_EXPOSURE for c in gh_deprecated_by_guid.values())

    print(f"GH ComponentServer: {total} total, {len(gh_deprecated_by_guid)} deprecated "
          f"({obsolete_count} obsolete, {hidden_count} hidden)")

    # Every usable component, for replacement matching
    print("Fetching healthy components for replacement matching...")
    usable_by_guid = {_guid(c): c for c in fetch_all_components(port) if _guid(c)}
    for comp in audit_data["components"]:
        if _guid(comp) and not _is_unusable(comp):
            usable_by_guid.setdefault(_guid(comp), comp)
    usable_by_name: dict[str, list[dict]] = {}
    for comp in usable_by_guid.values():
        if comp.get("name"):
            usable_by_name.setdefault(comp["name"].lower(), []).append(comp)
    print(f"Healthy components: {len(usable_by_guid)}")

    # Load our catalog
    print("Loading catalog...")
    catalog_guids = load_catalog_guids()
    print(f"Catalog: {len(catalog_guids)} components with GUIDs")

    # Cross-reference
    deprecated_in_catalog: list[dict] = []
    missing_from_gh: list[dict] = []
    healthy: list[dict] = []

    for guid, entry in catalog_guids.items():
        name = entry.get("name", "")
        if guid in gh_deprecated_by_guid:
            gh_comp = gh_deprecated_by_guid[guid]
            replacement = _find_replacement(gh_comp, usable_by_name.get(name.lower(), []))
            deprecated_in_catalog.append({
                "name": name,
                "guid": guid,
                "obsolete": gh_comp.get("obsolete", False),
                "exposure": gh_comp.get("exposure", 0),
                "exposure_label": gh_comp.get("exposureLabel", ""),
                "category": gh_comp.get("category", ""),
                "replacement_guid": _guid(replacement) if replacement else None,
                "replacement_name": replacement.get("name") if replacement else None,
            })
        elif guid in usable_by_guid:
            healthy.append({"name": name, "guid": guid})
        else:
            missing_from_gh.append({
                "name": name,
                "guid": guid,
                "note": "GUID not found in GH ComponentServer — plugin may not be loaded",
            })

    # Find notes that call a usable component deprecated
    wrongly_deprecated: list[dict] = []
    for guid, note_path in build_note_guid_index().items():
        if guid not in usable_by_guid:
            continue
        note = _load_note(note_path)
        if note.get("deprecated") and _is_audit_deprecation(note):
            wrongly_deprecated.append({
                "name": note.get("name", ""),
                "guid": guid,
                "deprecated_by": note.get("deprecated_by"),
            })

    # Find deprecated GH components NOT in our catalog
    deprecated_not_cataloged = []
    for guid, comp in gh_deprecated_by_guid.items():
        if guid not in catalog_guids:
            deprecated_not_cataloged.append({
                "name": comp.get("name", ""),
                "guid": guid,
                "exposure_label": comp.get("exposureLabel", ""),
            })

    report = {
        "summary": {
            "gh_total": total,
            "gh_obsolete": obsolete_count,
            "gh_hidden": hidden_count,
            "catalog_total": len(catalog_guids),
            "catalog_deprecated": len(deprecated_in_catalog),
            "catalog_missing_from_gh": len(missing_from_gh),
            "catalog_healthy": len(healthy),
            "catalog_wrongly_deprecated": len(wrongly_deprecated),
            "deprecated_not_in_catalog": len(deprecated_not_cataloged),
        },
        "deprecated_in_catalog": sorted(deprecated_in_catalog, key=lambda x: x["name"]),
        "wrongly_deprecated": sorted(wrongly_deprecated, key=lambda x: x["name"]),
        "missing_from_gh": sorted(missing_from_gh, key=lambda x: x["name"]),
        "deprecated_not_in_catalog": sorted(deprecated_not_cataloged, key=lambda x: x["name"]),
    }

    return report


def print_report(report: dict) -> None:
    """Print a human-readable summary."""
    s = report["summary"]
    print()
    print("=" * 60)
    print("COMPONENT DEPRECATION AUDIT REPORT")
    print("=" * 60)
    print(f"GH ComponentServer: {s['gh_total']} components")
    print(f"  Obsolete: {s['gh_obsolete']}")
    print(f"  Hidden:   {s['gh_hidden']}")
    print()
    print(f"Our Catalog: {s['catalog_total']} components")
    print(f"  Healthy:              {s['catalog_healthy']}")
    print(f"  DEPRECATED:           {s['catalog_deprecated']}")
    print(f"  Missing from GH:      {s['catalog_missing_from_gh']}")
    print(f"  Wrongly deprecated:   {s['catalog_wrongly_deprecated']}")
    print()

    if report["deprecated_in_catalog"]:
        print("-" * 60)
        print("DEPRECATED COMPONENTS IN OUR CATALOG:")
        print("-" * 60)
        for d in report["deprecated_in_catalog"]:
            repl = (f" -> replacement: {d['replacement_name']} ({d['replacement_guid']})"
                    if d.get("replacement_guid") else " -> NO REPLACEMENT FOUND")
            flags = []
            if d["obsolete"]:
                flags.append("OBSOLETE")
            if d["exposure"] == HIDDEN_EXPOSURE:
                flags.append("HIDDEN")
            flag_str = f" [{', '.join(flags)}]" if flags else ""
            print(f"  {d['name']:<40} {d['guid'][:12]}...{flag_str}{repl}")

    if report["wrongly_deprecated"]:
        print()
        print("-" * 60)
        print("USABLE COMPONENTS OUR NOTES CALL DEPRECATED:")
        print("-" * 60)
        for w in report["wrongly_deprecated"]:
            print(f"  {w['name']:<40} {w['guid'][:12]}...")

    if report["missing_from_gh"]:
        print()
        print("-" * 60)
        print(f"MISSING FROM GH ({s['catalog_missing_from_gh']} — plugin not loaded?):")
        print("-" * 60)
        for m in report["missing_from_gh"][:20]:
            print(f"  {m['name']:<40} {m['guid'][:12]}...")
        if s["catalog_missing_from_gh"] > 20:
            print(f"  ... and {s['catalog_missing_from_gh'] - 20} more")

    print()


def _deprecate(note: dict, entry: dict, unusable_guids: set[str]) -> dict:
    """Return the note marked deprecated, pointing at a usable replacement if known."""
    result = {
        **note,
        "deprecated": True,
        "deprecated_reason": "obsolete" if entry["obsolete"] else "hidden",
    }
    if entry.get("replacement_guid"):
        result["deprecated_by"] = entry["replacement_guid"]
        result["deprecated_replacement_name"] = entry["replacement_name"]
    elif (note.get("deprecated_by") or "").lower() in unusable_guids:
        result.pop("deprecated_by")
        result.pop("deprecated_replacement_name", None)
    return result


def _restore(note: dict) -> dict:
    """Return the note without any deprecation."""
    return {k: v for k, v in note.items() if k not in DEPRECATION_FIELDS}


def update_catalog(report: dict, dry_run: bool = False) -> int:
    """Bring note deprecations in line with the report. Returns count of changed notes."""
    unusable_guids = {
        d["guid"]
        for section in ("deprecated_in_catalog", "deprecated_not_in_catalog")
        for d in report[section]
    }

    # Build GUID -> note file path index (note filenames are NOT GUIDs)
    print("Building note file index...")
    guid_to_path = build_note_guid_index()
    print(f"Indexed {len(guid_to_path)} note files by GUID")

    changes: list[tuple[Path, dict, str]] = []
    for entry in report["deprecated_in_catalog"]:
        note_path = guid_to_path.get(entry["guid"])
        if not note_path:
            continue
        note = _load_note(note_path)
        if note.get("deprecated") and not _is_audit_deprecation(note):
            print(f"  Left alone: {note_path.name} ({entry['name']}), "
                  f"deprecated for another reason: {note['deprecated_reason']}")
            continue
        updated = _deprecate(note, entry, unusable_guids)
        if updated != note:
            repl = f" -> {updated['deprecated_by']}" if updated.get("deprecated_by") else ""
            changes.append((note_path, updated, f"deprecate {entry['name']}{repl}"))

    for entry in report["wrongly_deprecated"]:
        note_path = guid_to_path[entry["guid"]]
        note = _load_note(note_path)
        updated = _restore(note)
        if updated != note:
            changes.append((note_path, updated, f"restore {entry['name']}"))

    for note_path, updated, action in changes:
        print(f"  {'Would update' if dry_run else 'Updating'}: {note_path.name} ({action})")
        if dry_run:
            continue
        NOTES_WRITE_DIR.mkdir(parents=True, exist_ok=True)
        with open(NOTES_WRITE_DIR / note_path.name, "w", encoding="utf-8") as f:
            json.dump(updated, f, indent=2, ensure_ascii=False)

    print(f"{'Would update' if dry_run else 'Updated'} {len(changes)} component notes.")
    return len(changes)


def main():
    parser = argparse.ArgumentParser(description="Audit GH components for deprecation")
    parser.add_argument("--port", type=int, default=None, help="Rhino plugin port (auto-discovered if omitted)")
    parser.add_argument("--output", type=str, default=None, help="Save full report as JSON")
    parser.add_argument("--update", action="store_true", help="Bring component note deprecations in line with Grasshopper")
    parser.add_argument("--dry-run", action="store_true", help="Show what --update would change without writing")
    args = parser.parse_args()

    report = run_audit(args.port)
    print_report(report)

    if args.output:
        out_path = Path(args.output)
        with open(out_path, "w", encoding="utf-8") as f:
            json.dump(report, f, indent=2, ensure_ascii=False)
        print(f"Full report saved to {out_path}")

    if args.update or args.dry_run:
        update_catalog(report, dry_run=args.dry_run)


if __name__ == "__main__":
    main()
