# -*- coding: utf-8 -*-
"""Verify Rhino object provenance in-process and select matching Revit elements."""

import clr
clr.AddReference("System")
from System.Collections.Generic import List

from pyrevit import DB, forms, revit

import rook_client


def main():
    rhino_doc = rook_client.get_active_rhino_doc()
    if rhino_doc is None:
        forms.alert(
            "Rhino.Inside.Revit is not loaded or has no active Rhino document.",
            title="Rhino -> RookBIM",
        )
        return

    active_key = rook_client.get_active_revit_document_key(revit.doc)
    if not active_key:
        forms.alert(
            "Active Revit document has no persistent documentKey; refusing unverified selection sync.",
            title="RookBIM Provenance Guard",
        )
        return

    matched, skipped, failed_reads = rook_client.get_inprocess_rhino_selected_revit_objects(rhino_doc)
    if failed_reads:
        forms.alert(
            "Failed to read metadata from {0} selected Rhino object(s); aborting Revit selection.".format(
                len(failed_reads)
            ),
            title="RookBIM Metadata Error",
        )
        return

    if not matched:
        forms.alert(
            "Select at least one RookBIM-exported object in Rhino first.",
            title="Rhino -> RookBIM",
        )
        return

    missing = [item["rhinoObjectId"] for item in matched if not item.get("documentKey")]
    if missing:
        forms.alert(
            "{0} selected Rhino object(s) lack a 'revit.documentKey' provenance stamp; refusing unverified selection.".format(
                len(missing)
            ),
            title="RookBIM Provenance Guard",
        )
        return

    for item in matched:
        if item["documentKey"] != active_key:
            forms.alert(
                "Document provenance mismatch!\n\nRhino object '{0}' belongs to:\n{1}\n\nActive Revit document is:\n{2}".format(
                    item["rhinoObjectId"], item["documentKey"], active_key
                ),
                title="RookBIM Provenance Guard",
            )
            return

    revit_ids = List[DB.ElementId]()
    seen = set()
    unresolved = []
    for item in matched:
        uid = item.get("uniqueId")
        if not uid or uid in seen:
            continue
        seen.add(uid)
        elem = revit.doc.GetElement(uid)
        if elem is None:
            unresolved.append(uid)
        else:
            revit_ids.Add(elem.Id)

    if unresolved:
        forms.alert(
            "{0} selected Rhino object(s) reference deleted or missing Revit element(s); preserving current Revit selection.".format(
                len(unresolved)
            ),
            title="Rhino -> RookBIM",
        )
        return

    if revit_ids.Count == 0:
        forms.alert(
            "None of the selected Rhino object UniqueIds exist in the active Revit document.",
            title="Rhino -> RookBIM",
        )
        return

    revit.uidoc.Selection.SetElementIds(revit_ids)


if __name__ == "__main__":
    main()
