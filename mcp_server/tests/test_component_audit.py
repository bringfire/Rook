from rook.learning.component_audit import print_report


def _report(*components):
    return {
        "summary": {
            "gh_total": 3,
            "gh_obsolete": 1,
            "gh_hidden": 1,
            "catalog_total": 3,
            "catalog_healthy": 1,
            "catalog_deprecated": len(components),
            "catalog_missing_from_gh": 0,
        },
        "deprecated_in_catalog": list(components),
        "missing_from_gh": [],
    }


def _component(name, *, obsolete, exposure):
    return {
        "name": name,
        "guid": "00000000-0000-0000-0000-000000000001",
        "obsolete": obsolete,
        "exposure": exposure,
        "replacement_guid": None,
    }


def test_report_flags_only_real_hidden_exposure(capsys):
    """GH_Exposure.hidden is -1; 8 and 16 are the third and fourth toolbar rows."""
    print_report(_report(
        _component("Hidden One", obsolete=False, exposure=-1),
        _component("Old Third Row", obsolete=True, exposure=8),
        _component("Old Fourth Row", obsolete=True, exposure=16),
    ))

    lines = capsys.readouterr().out.splitlines()
    flags = {
        name: next(line for line in lines if name in line).split("[")[1].split("]")[0]
        for name in ("Hidden One", "Old Third Row", "Old Fourth Row")
    }
    assert flags == {
        "Hidden One": "HIDDEN",
        "Old Third Row": "OBSOLETE",
        "Old Fourth Row": "OBSOLETE",
    }
