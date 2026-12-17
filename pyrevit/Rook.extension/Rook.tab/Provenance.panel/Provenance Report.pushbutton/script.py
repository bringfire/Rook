# -*- coding: utf-8 -*-
"""Render an artifact-verified RookBIM provenance report in pyrevit.output."""

import os

from pyrevit import forms, revit, script

import rook_client


def _esc(val):
    if val is None:
        return ""
    text = unicode(val) if "unicode" in dir(__builtins__) else str(val)
    return (
        text.replace("&", "&amp;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
        .replace('"', "&quot;")
    )


def _short_hash(val, length=12):
    if not val:
        return "-"
    text = str(val)
    if text.startswith("sha256:"):
        return "sha256:" + text[7:7 + length] + "..."
    if len(text) > length + 8:
        return text[:length] + "..." + text[-6:]
    return text


def _verify_bundle_integrity(bundle, val, active_doc_key):
    doc_meta = val.get("document") or {}
    bundle_doc_key = (doc_meta.get("documentKey") or "").strip()
    same_document = bool(active_doc_key and bundle_doc_key and active_doc_key == bundle_doc_key)

    hashes = val.get("hashes") or {}
    expected_3dm = hashes.get("model3dm")
    expected_sidecar = hashes.get("sidecar")
    model_path = bundle.get("model3dm")
    sidecar_path = bundle.get("sidecar")

    if not (model_path and sidecar_path and os.path.isfile(model_path) and os.path.isfile(sidecar_path)):
        return False, same_document, "ARTIFACTS MISSING", "warn"

    actual_3dm = rook_client.compute_file_sha256(model_path)
    actual_sidecar = rook_client.compute_file_sha256(sidecar_path)
    if not (expected_3dm and expected_sidecar and actual_3dm == expected_3dm and actual_sidecar == expected_sidecar):
        return False, same_document, "HASH MISMATCH", "warn"

    if not same_document:
        return False, False, "OTHER DOCUMENT (LINKS DISABLED)", "warn"

    return True, True, "BIJECTION VERIFIED", "ok"


def _resolve_linkified_id(output, doc, uid, fallback_eid, allow_link):
    if allow_link and uid:
        try:
            elem = doc.GetElement(uid)
            if elem is not None:
                return output.linkify(elem.Id)
        except Exception:
            pass
    return '<span class="mono muted">{0}</span>'.format(_esc(fallback_eid or "-"))


def main():
    bundle = rook_client.load_last_bundle()
    if not bundle or not bundle.get("validationData"):
        forms.alert(
            "No RookBIM export bundle found yet. Run Export Preset (or rookbim_export_preset_to_rhino) first.",
            title="RookBIM Provenance Report",
        )
        return

    val = bundle.get("validationData") or {}
    sidecar = bundle.get("sidecarData") or {}
    doc_meta = val.get("document") or sidecar.get("document") or {}
    bundle_doc_key = (doc_meta.get("documentKey") or "").strip()
    summary = val.get("summary") or bundle.get("summary") or {}
    counts = val.get("counts") or {}
    hashes = val.get("hashes") or {}
    objects_audit = val.get("objects") or {}
    relationships = val.get("relationships") or sidecar.get("relationships") or {}

    active_doc_key = rook_client.get_active_revit_document_key(revit.doc)
    verified_ok, same_document, badge_text, badge_cls = _verify_bundle_integrity(
        bundle, val, active_doc_key
    )

    rhino_doc = rook_client.get_active_rhino_doc()
    rhino_selected = []
    rhino_read_errors = []
    if rhino_doc is not None:
        rhino_selected, _, rhino_read_errors = rook_client.get_inprocess_rhino_selected_revit_objects(rhino_doc)

    output = script.get_output()
    output.set_title("RookBIM Provenance")

    ordinary_resolved = int(counts.get("resolved", 0) or 0)
    all_rooms = list(sidecar.get("rooms") or [])
    rooms_mode = (((sidecar.get("request") or {}).get("rooms")) or "").strip().lower()
    rooms_have_geometry = rooms_mode not in ("labels_only", "labelsonly", "exclude")
    materialized_rooms = [
        rm for rm in all_rooms
        if rooms_have_geometry and rm.get("geometryRepresentation") in ("room_mesh", "room_volume_brep")
    ]
    label_only_rooms_count = len(all_rooms) - len(materialized_rooms)
    revit_total_count = ordinary_resolved + len(materialized_rooms)
    revit_kpi_label = "Revit Items" if materialized_rooms else "Revit Elements"

    exported_count = (
        int(counts.get("exportedBrep", 0) or 0)
        + int(counts.get("exportedMesh", 0) or 0)
        + int(counts.get("exportedBboxProxy", 0) or 0)
        + len(materialized_rooms)
    )
    rhino_obj_count = objects_audit.get("objectCount") or bundle.get("importedObjectCount") or exported_count
    layer_count = (summary.get("layers") or {}).get("count") or len(objects_audit.get("layerPaths") or [])

    levels_list = list(summary.get("levels") or [])
    if not levels_list:
        seen_lvls = []
        for lm in (relationships.get("levelMembership") or []):
            ln = lm.get("levelName")
            if ln and ln not in seen_lvls:
                seen_lvls.append(ln)
        for rm in all_rooms:
            ln = rm.get("level")
            if ln and ln not in seen_lvls:
                seen_lvls.append(ln)
        levels_list = seen_lvls

    badge_html = '<span class="badge {cls}">{txt}</span>'.format(cls=badge_cls, txt=_esc(badge_text))

    css = """
    <style>
      body { font-family: "Segoe UI", Arial, sans-serif; color: #1E293B; background: #F8FAFC; margin: 10px; font-size: 12px; }
      .hdr { display: flex; justify-content: space-between; align-items: center; border-bottom: 2px solid #3B6E9C; padding-bottom: 6px; margin-bottom: 8px; }
      .title { font-size: 14px; font-weight: 700; color: #0F172A; letter-spacing: 0.3px; }
      .badge { font-size: 10px; font-weight: 700; padding: 2px 7px; border-radius: 3px; }
      .badge.ok { background: #DCFCE7; color: #166534; border: 1px solid #86EFAC; }
      .badge.warn { background: #FEF3C7; color: #92400E; border: 1px solid #FCD34D; }
      .meta { background: #FFFFFF; border: 1px solid #E2E8F0; border-radius: 4px; padding: 7px 9px; margin-bottom: 8px; line-height: 1.5; }
      .meta code { background: #F1F5F9; padding: 1px 4px; border-radius: 2px; font-family: Consolas, monospace; font-size: 11px; color: #0F172A; }
      .kpi-row { width: 100%; border-collapse: separate; border-spacing: 6px 0; margin: 0 -6px 8px -6px; }
      .kpi { background: #FFFFFF; border: 1px solid #E2E8F0; border-top: 3px solid #3B6E9C; border-radius: 4px; padding: 6px 8px; text-align: center; width: 25%; }
      .kpi-val { font-size: 17px; font-weight: 700; color: #0F172A; }
      .kpi-lbl { font-size: 10px; color: #64748B; text-transform: uppercase; letter-spacing: 0.4px; }
      .sync-box { background: #EFF6FF; border: 1px solid #93C5FD; border-left: 4px solid #3B6E9C; border-radius: 4px; padding: 7px 9px; margin-bottom: 8px; }
      .sync-box.warn { background: #FFFBEB; border-color: #FCD34D; border-left-color: #D97706; }
      .sync-hdr { font-weight: 700; color: #1E3A8A; margin-bottom: 4px; font-size: 11px; text-transform: uppercase; letter-spacing: 0.4px; }
      h3 { font-size: 11px; text-transform: uppercase; letter-spacing: 0.5px; color: #475569; margin: 8px 0 4px 0; }
      table.grid { width: 100%; border-collapse: collapse; background: #FFFFFF; border: 1px solid #E2E8F0; font-size: 11px; margin-bottom: 8px; }
      table.grid th { background: #F1F5F9; color: #334155; text-align: left; padding: 4px 6px; border-bottom: 1px solid #CBD5E1; font-weight: 600; }
      table.grid td { padding: 4px 6px; border-bottom: 1px solid #F1F5F9; }
      table.grid tr.hl { background: #EFF6FF; font-weight: 600; }
      .mono { font-family: Consolas, monospace; font-size: 11px; }
      .muted { color: #64748B; }
    </style>
    """

    meta_html = (
        '<div class="meta">'
        '<b>Model:</b> {model} &nbsp;|&nbsp; <b>Preset:</b> <code>{preset}</code><br/>'
        '<b>Layer Scheme:</b> <code>{layer_pol}</code> &nbsp;|&nbsp; <b>Color:</b> <code>{color_pol}</code><br/>'
        '<b>Levels:</b> <code>{levels}</code><br/>'
        '<b>Bundle Hash:</b> <code>{h_3dm}</code> &nbsp;|&nbsp; <b>DocKey:</b> <code>{dkey}</code>'
        '</div>'
    ).format(
        model=_esc(doc_meta.get("title") or "-"),
        preset=_esc(summary.get("preset") or bundle.get("preset") or "structural"),
        layer_pol=_esc(summary.get("layerPolicy") or "by_level_then_category"),
        color_pol=_esc(summary.get("colorPolicy") or "by_category"),
        levels=_esc(", ".join(levels_list) if levels_list else "All"),
        h_3dm=_esc(_short_hash(hashes.get("model3dm"))),
        dkey=_esc(_short_hash(bundle_doc_key, 16)),
    )

    kpi_html = (
        '<table class="kpi-row"><tr>'
        '<td class="kpi"><div class="kpi-val">{revit_n}</div><div class="kpi-lbl">{revit_lbl}</div></td>'
        '<td class="kpi"><div class="kpi-val">{rhino_n}</div><div class="kpi-lbl">Rhino Objects</div></td>'
        '<td class="kpi"><div class="kpi-val">{layers_n}</div><div class="kpi-lbl">Layers</div></td>'
        '<td class="kpi"><div class="kpi-val">{levels_n}</div><div class="kpi-lbl">Levels</div></td>'
        '</tr></table>'
    ).format(
        revit_n=_esc(revit_total_count),
        revit_lbl=_esc(revit_kpi_label),
        rhino_n=_esc(rhino_obj_count),
        layers_n=_esc(layer_count),
        levels_n=_esc(len(levels_list) if levels_list else "-"),
    )

    sync_html = ""
    selected_uids = set()
    if rhino_read_errors:
        sync_html += (
            '<div class="sync-box warn">'
            '<div class="sync-hdr">Rhino Selection Read Warning</div>'
            'Failed to read attributes from {0} selected Rhino object(s).'
            '</div>'
        ).format(len(rhino_read_errors))

    if rhino_selected:
        focus = rhino_selected[0]
        focus_uid = focus.get("uniqueId") or ""
        focus_key = (focus.get("documentKey") or "").strip()
        focus_same_doc = bool(active_doc_key and focus_key and active_doc_key == focus_key)
        if verified_ok and focus_same_doc:
            selected_uids.add(focus_uid)
        eid_link = _resolve_linkified_id(output, revit.doc, focus_uid, focus.get("elementId"), focus_same_doc)
        fam_type = " : ".join([x for x in (focus.get("family"), focus.get("type")) if x]) or "-"
        box_cls = "sync-box" if focus_same_doc else "sync-box warn"
        hdr_txt = (
            "Active Rhino Selection &#8596; Revit Provenance"
            if focus_same_doc
            else "Active Rhino Selection (Unverified / Other Document)"
        )
        sync_html += (
            '<div class="{cls}">'
            '<div class="sync-hdr">{hdr}</div>'
            '<b>Revit ElementId:</b> {eid} &nbsp;|&nbsp; <b>Level:</b> <code>{lvl}</code><br/>'
            '<b>Category:</b> {cat} &nbsp;|&nbsp; <b>Type:</b> {ft}<br/>'
            '<b>UniqueId:</b> <span class="mono">{uid}</span><br/>'
            '<b>Rhino Layer:</b> <span class="mono">{layer}</span>'
            '</div>'
        ).format(
            cls=box_cls,
            hdr=hdr_txt,
            eid=eid_link,
            lvl=_esc(focus.get("level") or "-"),
            cat=_esc(focus.get("category") or "-"),
            ft=_esc(fam_type),
            uid=_esc(focus_uid or "-"),
            layer=_esc(focus.get("layer") or "-"),
        )

    cat_rows = []
    for rc in (summary.get("resolvedCategories") or []):
        cat_rows.append(
            "<tr><td>{cat}</td><td>{res}</td><td>{exp}</td><td>{fail}</td></tr>".format(
                cat=_esc(rc.get("category")),
                res=_esc(rc.get("resolved", 0)),
                exp=_esc(rc.get("exported", 0)),
                fail=_esc(rc.get("failed", 0)),
            )
        )
    if all_rooms:
        cat_rows.append(
            "<tr><td>Rooms (Materialized / Label-only)</td><td>{res}</td><td>{exp}</td><td>{lbl} label-only</td></tr>".format(
                res=len(all_rooms),
                exp=len(materialized_rooms),
                lbl=label_only_rooms_count,
            )
        )
    cat_table = (
        '<h3>Category Breakdown</h3>'
        '<table class="grid"><tr><th>Category</th><th>Resolved</th><th>Exported</th><th>Notes</th></tr>'
        + "".join(cat_rows)
        + "</table>"
    ) if cat_rows else ""

    # Combine ordinary exported elements and materialized rooms for the keyed sample table.
    keyed_items = []
    for elem in (sidecar.get("elements") or []):
        if elem.get("geometryQuality") == "failed":
            continue
        ident = elem.get("identity") or {}
        keyed_items.append({
            "uid": ident.get("uniqueId") or "",
            "eid": ident.get("elementId"),
            "doc_key": (ident.get("documentKey") or "").strip(),
            "category": elem.get("category") or "-",
            "label": " : ".join([x for x in (elem.get("family"), elem.get("type")) if x]) or (elem.get("name") or "-"),
            "level": ((elem.get("labels") or {}).get("level") or {}).get("value") or "-",
        })
    for rm in materialized_rooms:
        rm_label = " ".join([x for x in (rm.get("number"), rm.get("name")) if x]) or "Room"
        keyed_items.append({
            "uid": rm.get("uniqueId") or "",
            "eid": rm.get("elementId"),
            "doc_key": bundle_doc_key,
            "category": "Rooms",
            "label": rm_label,
            "level": rm.get("level") or "-",
        })

    def _is_row_eligible(item):
        return bool(verified_ok and bundle_doc_key and item["doc_key"] == bundle_doc_key)

    prioritized = [
        item for item in keyed_items
        if item["uid"] in selected_uids and _is_row_eligible(item)
    ]
    others = [item for item in keyed_items if item not in prioritized]
    sample = (prioritized + others)[:8]

    elem_rows = []
    for item in sample:
        uid = item["uid"]
        allow_row_link = _is_row_eligible(item)
        row_cls = ' class="hl"' if (allow_row_link and uid in selected_uids) else ""
        elem_rows.append(
            "<tr{cls}><td>{eid}</td><td>{cat}</td><td>{ft}</td><td>{lvl}</td><td class=\"mono muted\">{uid}</td></tr>".format(
                cls=row_cls,
                eid=_resolve_linkified_id(output, revit.doc, uid, item["eid"], allow_row_link),
                cat=_esc(item["category"]),
                ft=_esc(item["label"]),
                lvl=_esc(item["level"]),
                uid=_esc(_short_hash(uid, 10)),
            )
        )

    if verified_ok:
        table_hdr = "<h3>Keyed Elements (Click ID to Focus in Revit)</h3>"
    elif same_document:
        table_hdr = "<h3>Keyed Elements (Links Disabled &mdash; {0})</h3>".format(_esc(badge_text))
    else:
        table_hdr = "<h3>Keyed Elements (Links Disabled &mdash; Different Revit Document)</h3>"

    elem_table = (
        table_hdr
        + '<table class="grid"><tr><th>ElementId</th><th>Category</th><th>Family : Type</th><th>Level</th><th>UniqueId</th></tr>'
        + "".join(elem_rows)
        + "</table>"
    ) if elem_rows else ""

    html = (
        css
        + '<div class="hdr"><span class="title">ROOKBIM // PROVENANCE AUDIT</span>'
        + badge_html
        + "</div>"
        + meta_html
        + kpi_html
        + sync_html
        + cat_table
        + elem_table
    )
    output.print_html(html)


if __name__ == "__main__":
    main()
