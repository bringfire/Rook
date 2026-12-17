# -*- coding: utf-8 -*-
"""Select Rhino objects matching the current Revit selection (in-process + verified)."""

from pyrevit import forms, revit

import rook_client


def main():
    rhino_doc = rook_client.get_active_rhino_doc()
    if rhino_doc is None:
        forms.alert(
            "Rhino.Inside.Revit is not loaded or has no active Rhino document.",
            title="RookBIM -> Rhino",
        )
        return

    active_doc_key = rook_client.get_active_revit_document_key(revit.doc)
    if not active_doc_key:
        forms.alert(
            "Active Revit document has no persistent documentKey; refusing unverified selection sync.",
            title="RookBIM Provenance Guard",
        )
        return

    sel_ids = list(revit.uidoc.Selection.GetElementIds())
    if not sel_ids:
        forms.alert("Select one or more Revit elements first.", title="RookBIM -> Rhino")
        return

    target_uids = set()
    for eid in sel_ids:
        elem = revit.doc.GetElement(eid)
        if elem is not None and getattr(elem, "UniqueId", None):
            target_uids.add(elem.UniqueId)

    search = rook_client.find_inprocess_rhino_objects_by_revit_uids(
        rhino_doc,
        target_uids,
        active_doc_key,
    )
    failed_reads = search["failedReads"]
    matched = search["matched"]
    unselectable = search["unselectable"]
    missing_prov = search["missingProvenance"]
    mismatched = search["mismatched"]

    if failed_reads:
        forms.alert(
            "Failed to read metadata from {0} Rhino object(s); preserving existing Rhino selection.".format(
                len(failed_reads)
            ),
            title="RookBIM Metadata Error",
        )
        return

    if mismatched:
        forms.alert(
            "Provenance mismatch: {0} matching Rhino object(s) belong to a different Revit document.".format(
                len(mismatched)
            ),
            title="RookBIM Provenance Guard",
        )
        return

    if missing_prov and not matched and not unselectable:
        forms.alert(
            "{0} matching Rhino object(s) lack a 'revit.documentKey' stamp; re-export with standard/full metadata.".format(
                len(missing_prov)
            ),
            title="RookBIM Provenance Guard",
        )
        return

    if not matched:
        if unselectable:
            forms.alert(
                "Found {0} matching Rhino object(s), but all are on locked or hidden layers; existing Rhino selection preserved.".format(
                    len(unselectable)
                ),
                title="RookBIM -> Rhino",
            )
            return
        forms.alert(
            "No verified Rhino objects matched the {0} selected Revit element(s).".format(len(target_uids)),
            title="RookBIM -> Rhino",
        )
        return

    prev_selected = [o for o in rhino_doc.Objects.GetSelectedObjects(False, False)]
    rhino_doc.Objects.UnselectAll()
    selected_count = 0
    for obj in matched:
        if obj.Select(True) > 0:
            selected_count += 1

    if selected_count == 0:
        for prev in prev_selected:
            try:
                prev.Select(True)
            except Exception:
                pass
        rhino_doc.Views.Redraw()
        forms.alert(
            "Matching Rhino objects could not be selected; previous Rhino selection restored.",
            title="RookBIM -> Rhino",
        )
        return

    rhino_doc.Views.Redraw()
    if unselectable:
        forms.alert(
            "Selected {0} Rhino object(s); skipped {1} locked or hidden match(es).".format(
                selected_count, len(unselectable)
            ),
            title="RookBIM -> Rhino",
        )


if __name__ == "__main__":
    main()
