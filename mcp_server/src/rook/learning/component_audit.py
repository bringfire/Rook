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
from ..runtime_paths import (
    get_bundled_knowledge_root,
    resolve_readable_knowledge_path,
    resolve_writable_knowledge_path,
)

TIERED_PATH = resolve_readable_knowledge_path("gh", "tiered_knowledge.json")
BUNDLED_NOTES_DIR = get_bundled_knowledge_root() / "gh" / "notes"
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


def fetch_audit(base: str) -> dict:
    """Call /gh/library?audit=true and return deprecated components."""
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


def fetch_all_components(base: str) -> list[dict]:
    """Fetch all non-deprecated components for replacement matching."""
    resp = httpx.get(
        f"{base}/gh/library",
        params={"limit": "10000"},
        timeout=60.0, headers=NATIVE_CLIENT_HEADERS
    )
    resp.raise_for_status()
    result = resp.json()
    if not result.get("success"):
        raise RuntimeError(f"Component list call failed: {result.get('data')}")
    if result["data"].get("truncated"):
        raise RuntimeError("Component list is incomplete; replacements cannot be judged from it.")
    return result["data"]["components"]


def _guid(comp: dict) -> str:
    return (comp.get("guid") or "").lower()


def _is_unusable(comp: dict) -> bool:
    """True for obsolete or hidden components.

    Checked here as well as in the plug-in: versions up to 1.9.2 also list
    visible third- and fourth-row components as deprecated.
    """
    return comp["obsolete"] or comp["exposure"] == HIDDEN_EXPOSURE


def _check_audit_records(components: list[dict]) -> None:
    """Refuse an audit answer that cannot tell usable from unusable components."""
    for comp in components:
        for field, kind in (("obsolete", bool), ("exposure", int)):
            if not isinstance(comp.get(field), kind):
                raise RuntimeError(f"Audit record without a valid '{field}': {comp}")
    if not any(comp["exposure"] == HIDDEN_EXPOSURE for comp in components):
        raise RuntimeError(
            "The audit lists no hidden components, but every Grasshopper has some. "
            "This Rook plug-in cannot recognise them; update it and run the audit again."
        )


def _find_replacement(comp: dict, candidates: list[dict]) -> dict | None:
    """Pick the usable successor of an unusable component, or None if unclear.

    A shared name is not enough: "Volume" is a measurement in Surface and a
    goal in Kangaroo2, and "Object Linetype" is a parameter in one Rhino panel
    and a component in another. The successor must be the only candidate on
    the same panel.
    """
    def panel(c: dict) -> tuple:
        return c.get("category"), c.get("subCategory")

    if not all(panel(comp)):
        return None
    same_panel = [c for c in candidates if panel(c) == panel(comp)]
    return same_panel[0] if len(same_panel) == 1 else None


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


def load_component_notes() -> dict[str, list[dict]]:
    """Return component notes by component GUID, as UnifiedStore sees them.

    Writable notes replace bundled ones with the same note_id; files that
    cannot be read are skipped, so they never hide a bundled note. A component
    can have several notes, e.g. one made by the consolidator's repair mode.
    """
    by_note_id: dict[str, dict] = {}
    for folder in (BUNDLED_NOTES_DIR, NOTES_WRITE_DIR):
        for path in folder.glob("*.json"):
            try:
                note = json.loads(path.read_text(encoding="utf-8"))
                by_note_id[note["note_id"]] = note
            except Exception as e:
                print(f"Warning: skipped unreadable note {path}: {e}")

    by_guid: dict[str, list[dict]] = {}
    for note in by_note_id.values():
        guid = (note.get("type_data") or {}).get("guid")
        if note.get("note_type", "component") == "component" and isinstance(guid, str) and guid:
            by_guid.setdefault(guid.lower(), []).append(note)
    return by_guid


def _is_audit_deprecation(note: dict) -> bool:
    """True if this audit may change the note's deprecation."""
    reason = note.get("deprecated_reason")
    if not reason:
        return True
    return isinstance(reason, str) and set(reason.split("|")) <= AUDIT_REASON_WORDS


def _linked_guid(note: dict) -> str | None:
    """GUID of the replacement a deprecated note names, if any."""
    link = note.get("deprecated_by")
    return link.lower() if note.get("deprecated") and isinstance(link, str) else None


def run_audit(port: int | None = None) -> dict:
    """Run the full audit and return a structured report."""
    base = _resolve_base_url(port)
    print(f"Fetching component audit from {base}...")
    audit_data = fetch_audit(base)
    _check_audit_records(audit_data["components"])

    gh_deprecated_by_guid = {
        _guid(c): c for c in audit_data["components"] if _guid(c) and _is_unusable(c)
    }
    total = audit_data.get("totalScanned", 0)
    obsolete_count = sum(c["obsolete"] for c in gh_deprecated_by_guid.values())
    hidden_count = sum(c["exposure"] == HIDDEN_EXPOSURE for c in gh_deprecated_by_guid.values())

    print(f"GH ComponentServer: {total} total, {len(gh_deprecated_by_guid)} deprecated "
          f"({obsolete_count} obsolete, {hidden_count} hidden)")

    # Every usable component, for replacement matching. The audit answer wins
    # if the two disagree about a component.
    print("Fetching healthy components for replacement matching...")
    usable_by_guid = {
        _guid(c): c
        for c in [*fetch_all_components(base), *audit_data["components"]]
        if _guid(c) and _guid(c) not in gh_deprecated_by_guid
    }
    print(f"Healthy components: {len(usable_by_guid)}")

    # Load our catalog
    print("Loading catalog...")
    catalog_guids = load_catalog_guids()
    print(f"Catalog: {len(catalog_guids)} components with GUIDs")

    print("Loading notes...")
    notes = load_component_notes()
    # Notes this audit will not restore are no use as a replacement
    stays_deprecated = {
        guid for guid, same_guid in notes.items()
        for note in same_guid
        if note.get("deprecated")
        and not (guid in usable_by_guid and _is_audit_deprecation(note))
    }
    candidates_by_name: dict[str, list[dict]] = {}
    for guid, comp in usable_by_guid.items():
        if comp.get("name") and guid not in stays_deprecated:
            candidates_by_name.setdefault(comp["name"].lower(), []).append(comp)

    # Cross-reference
    deprecated_in_catalog: list[dict] = []
    missing_from_gh: list[dict] = []
    healthy: list[dict] = []

    for guid, entry in catalog_guids.items():
        name = entry.get("name", "")
        if guid in gh_deprecated_by_guid:
            gh_comp = gh_deprecated_by_guid[guid]
            replacement = _find_replacement(gh_comp, candidates_by_name.get(name.lower(), []))
            replacement_guid = _guid(replacement) if replacement else None
            replacement_name = replacement.get("name") if replacement else None
            if replacement is None:
                # Keep an existing link if its target's plugin is not loaded, or
                # if it is a usable component on the same tab.
                for note in notes.get(guid, []):
                    linked = _linked_guid(note)
                    target = usable_by_guid.get(linked)
                    if (
                        linked
                        and linked not in gh_deprecated_by_guid
                        and linked not in stays_deprecated
                        and (target is None or target.get("category") == gh_comp.get("category"))
                    ):
                        replacement_guid = linked
                        replacement_name = note.get("deprecated_replacement_name")
                        break
            deprecated_in_catalog.append({
                "name": name,
                "guid": guid,
                "obsolete": gh_comp.get("obsolete", False),
                "exposure": gh_comp.get("exposure", 0),
                "exposure_label": gh_comp.get("exposureLabel", ""),
                "category": gh_comp.get("category", ""),
                "replacement_guid": replacement_guid,
                "replacement_name": replacement_name,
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
    wrongly_deprecated = [
        {"name": note.get("name", ""), "guid": guid, "deprecated_by": note.get("deprecated_by")}
        for guid, same_guid in notes.items()
        for note in same_guid
        if note.get("deprecated") and guid in usable_by_guid and guid not in stays_deprecated
    ]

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


def _deprecate(note: dict, entry: dict) -> dict:
    """Return the note marked deprecated, with the entry's reason and replacement."""
    result = {
        **note,
        "deprecated": True,
        "deprecated_reason": "obsolete" if entry["obsolete"] else "hidden",
    }
    for field, value in (
        ("deprecated_by", entry["replacement_guid"]),
        ("deprecated_replacement_name", entry["replacement_name"]),
    ):
        if value:
            result[field] = value
        else:
            result.pop(field, None)
    return result


def _restore(note: dict) -> dict:
    """Return the note without any deprecation."""
    return {k: v for k, v in note.items() if k not in DEPRECATION_FIELDS}


def update_catalog(report: dict, dry_run: bool = False) -> int:
    """Bring note deprecations in line with the report. Returns count of changed notes."""
    notes = load_component_notes()
    print(f"Loaded notes for {len(notes)} components")
    changes: list[tuple[dict, str]] = []

    # Restore first: a replacement must not have a note that stays deprecated.
    for guid in dict.fromkeys(entry["guid"] for entry in report["wrongly_deprecated"]):
        for i, note in enumerate(notes.get(guid, [])):
            if note.get("deprecated") and _is_audit_deprecation(note):
                notes[guid][i] = _restore(note)
                changes.append((notes[guid][i], f"restore {note.get('name', '')}"))

    for entry in report["deprecated_in_catalog"]:
        if any(n.get("deprecated") for n in notes.get(entry["replacement_guid"], [])):
            entry = {**entry, "replacement_guid": None, "replacement_name": None}
        for note in notes.get(entry["guid"], []):
            if note.get("deprecated") and not _is_audit_deprecation(note):
                print(f"  Left alone: {note['note_id']} ({entry['name']}), "
                      f"deprecated for another reason: {note['deprecated_reason']}")
                continue
            updated = _deprecate(note, entry)
            if updated != note:
                repl = f" -> {updated['deprecated_by']}" if updated.get("deprecated_by") else ""
                changes.append((updated, f"deprecate {entry['name']}{repl}"))

    for note, action in changes:
        print(f"  {'Would update' if dry_run else 'Updating'}: {note['note_id']} ({action})")
        if dry_run:
            continue
        NOTES_WRITE_DIR.mkdir(parents=True, exist_ok=True)
        with open(NOTES_WRITE_DIR / f"{note['note_id']}.json", "w", encoding="utf-8") as f:
            json.dump(note, f, indent=2, ensure_ascii=False)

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
