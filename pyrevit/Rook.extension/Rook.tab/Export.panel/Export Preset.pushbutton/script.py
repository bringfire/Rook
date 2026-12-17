# -*- coding: utf-8 -*-
"""Export a curated RookBIM preset asynchronously (deadlock-free) to Rhino."""

import os
import tempfile
import time

from pyrevit import DB, forms, revit

import rook_client


PRESETS = [
    "structural",
    "architectural_shell",
    "interiors",
    "openings_and_hosts",
    "rooms_and_spaces",
]


def _collect_level_names(doc):
    levels = list(DB.FilteredElementCollector(doc).OfClass(DB.Level))
    levels.sort(key=lambda lvl: lvl.Elevation)
    return [lvl.Name for lvl in levels if getattr(lvl, "Name", None)]


def main():
    rhino_doc = rook_client.get_active_rhino_doc()
    if rhino_doc is None:
        forms.alert(
            "Rhino.Inside.Revit is not loaded or has no active Rhino document.",
            title="RookBIM Export",
        )
        return

    expected_rhino_sn = int(rhino_doc.RuntimeSerialNumber)

    port, host_gen_id = rook_client.discover_rhino_target()
    if not port:
        forms.alert(
            "No verified RookNative / Rhino.Inside listener was found for this Revit process.",
            title="RookBIM Export",
        )
        return

    expected_doc_key = rook_client.get_active_revit_document_key(revit.doc)
    if not expected_doc_key:
        forms.alert(
            "Active Revit document has no persistent documentKey (unsaved, detached, cloud, or family documents cannot be provenance-verified).",
            title="RookBIM Export",
        )
        return

    preset = forms.SelectFromList.show(
        PRESETS,
        title="RookBIM Export Preset",
        button_name="Select Preset",
        multiselect=False,
    )
    if not preset:
        return

    level_names = _collect_level_names(revit.doc)
    selected_levels = None
    if level_names:
        picked_levels = forms.SelectFromList.show(
            level_names,
            title="Filter Levels (Cancel or Empty = All Levels)",
            button_name="Export to Rhino",
            multiselect=True,
        )
        if picked_levels:
            selected_levels = list(picked_levels)

    export_dir = os.path.join(tempfile.gettempdir(), "rookbim-export-to-rhino")
    if not os.path.isdir(export_dir):
        os.makedirs(export_dir)
    bundle_name = "{0}-{1}".format(preset, time.strftime("%Y%m%d-%H%M%S"))

    req = {
        "preset": preset,
        "scope": "document",
        "layerPolicy": "by_level_then_category",
        "namePolicy": "readable_with_id",
        "metadataProfile": "standard",
        "colorPolicy": "by_category",
        "output": {
            "directory": export_dir,
            "name": bundle_name,
            "units": "meters",
            "overwrite": True,
        },
    }
    if selected_levels:
        req["levels"] = selected_levels

    # Run HTTP export + import off the Revit UI thread so EnqueueIdlingAction never deadlocks.
    rook_client.run_async_export_workflow(
        revit.uidoc.Application,
        req,
        expected_doc_key,
        expected_rhino_sn,
        export_dir,
        bundle_name,
        preset,
        port,
        expected_host_gen_id=host_gen_id,
    )


if __name__ == "__main__":
    main()
