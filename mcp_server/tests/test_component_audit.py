import json
from pathlib import Path

import pytest

from rook.learning import component_audit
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
            "catalog_wrongly_deprecated": 0,
        },
        "deprecated_in_catalog": list(components),
        "wrongly_deprecated": [],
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


# --- run_audit / update_catalog against a fake Grasshopper and note store ---

VISIBLE_VOLUME = "7c0523e8-79c9-45a2-8777-cf0d46bc5432"
HIDDEN_VOLUME = "224f7648-5956-4b26-80d9-8d771f3dfd5d"
KANGAROO_VOLUME = "26efde70-0000-0000-0000-000000000000"


def _gh(guid, name="Volume", category="Surface", sub="Analysis", exposure=8, obsolete=False):
    return {
        "guid": guid,
        "name": name,
        "category": category,
        "subCategory": sub,
        "exposure": exposure,
        "obsolete": obsolete,
        "exposureLabel": "hidden" if exposure == -1 else "tertiary",
    }


class _Store:
    def __init__(self, monkeypatch, root):
        self.monkeypatch = monkeypatch
        self.root = root
        self.notes = root / "notes"
        self.notes.mkdir()
        self.tiered = {}
        monkeypatch.setattr(component_audit, "NOTES_DIR", self.notes)
        monkeypatch.setattr(component_audit, "NOTES_WRITE_DIR", self.notes)
        monkeypatch.setattr(component_audit, "TIERED_PATH", root / "tiered.json")
        monkeypatch.setattr(component_audit, "_resolve_base_url", lambda port=None: "http://test")

    def add(self, note_id, guid, name="Volume", **fields):
        self.tiered[guid] = {"name": name}
        note = {"note_id": note_id, "name": name, "type_data": {"guid": guid}, **fields}
        (self.notes / f"{note_id}.json").write_text(json.dumps(note), encoding="utf-8")

    def read(self, note_id):
        return json.loads((self.notes / f"{note_id}.json").read_text(encoding="utf-8"))

    def deprecation(self, note_id):
        return {k: v for k, v in self.read(note_id).items() if k.startswith("deprecated")}

    def audit(self, *, healthy=(), listed=()):
        (self.root / "tiered.json").write_text(
            json.dumps({"components": self.tiered}), encoding="utf-8")
        self.monkeypatch.setattr(component_audit, "fetch_all_components", lambda port=None: list(healthy))
        self.monkeypatch.setattr(
            component_audit, "fetch_audit", lambda port=None: {"components": list(listed)})
        return component_audit.run_audit()


@pytest.fixture
def store(monkeypatch, tmp_path):
    return _Store(monkeypatch, tmp_path)


def test_update_turns_a_backwards_deprecation_around(store):
    store.add("comp_visible", VISIBLE_VOLUME, deprecated=True, deprecated_by=HIDDEN_VOLUME)
    store.add("comp_hidden", HIDDEN_VOLUME)

    report = store.audit(
        healthy=[_gh(VISIBLE_VOLUME)],
        listed=[_gh(HIDDEN_VOLUME, exposure=-1, obsolete=True)],
    )
    assert component_audit.update_catalog(report) == 2

    assert store.deprecation("comp_visible") == {}
    assert store.deprecation("comp_hidden") == {
        "deprecated": True,
        "deprecated_reason": "obsolete",
        "deprecated_by": VISIBLE_VOLUME,
        "deprecated_replacement_name": "Volume",
    }


def test_second_update_changes_nothing(store):
    store.add("comp_visible", VISIBLE_VOLUME, deprecated=True, deprecated_by=HIDDEN_VOLUME)
    store.add("comp_hidden", HIDDEN_VOLUME)
    live = dict(healthy=[_gh(VISIBLE_VOLUME)], listed=[_gh(HIDDEN_VOLUME, exposure=-1)])

    report = store.audit(**live)
    component_audit.update_catalog(report)
    assert component_audit.update_catalog(report) == 0
    assert component_audit.update_catalog(store.audit(**live)) == 0


def test_dry_run_reports_both_changes_and_writes_nothing(store, capsys):
    store.add("comp_visible", VISIBLE_VOLUME, deprecated=True, deprecated_by=HIDDEN_VOLUME)
    store.add("comp_hidden", HIDDEN_VOLUME)
    before = (store.read("comp_visible"), store.read("comp_hidden"))

    report = store.audit(healthy=[_gh(VISIBLE_VOLUME)], listed=[_gh(HIDDEN_VOLUME, exposure=-1)])
    assert component_audit.update_catalog(report, dry_run=True) == 2

    out = capsys.readouterr().out
    assert "comp_visible" in out and "comp_hidden" in out
    assert (store.read("comp_visible"), store.read("comp_hidden")) == before


def test_reason_says_hidden_not_the_toolbar_row(store):
    store.add("comp_hidden", HIDDEN_VOLUME)
    store.add("comp_obsolete", VISIBLE_VOLUME)

    component_audit.update_catalog(store.audit(listed=[
        _gh(HIDDEN_VOLUME, exposure=-1),
        _gh(VISIBLE_VOLUME, exposure=16, obsolete=True),
    ]))

    assert store.read("comp_hidden")["deprecated_reason"] == "hidden"
    assert store.read("comp_obsolete")["deprecated_reason"] == "obsolete"


def test_replacement_is_not_an_unrelated_component_with_the_same_name(store):
    """Kangaroo2 has its own "Volume": a goal, not a measurement."""
    store.add("comp_hidden", HIDDEN_VOLUME)
    kangaroo = _gh(KANGAROO_VOLUME, category="Kangaroo2", sub="Goals-Mesh")
    hidden = _gh(HIDDEN_VOLUME, exposure=-1)

    alone = store.audit(healthy=[kangaroo], listed=[hidden])
    assert alone["deprecated_in_catalog"][0]["replacement_guid"] is None

    both = store.audit(healthy=[kangaroo, _gh(VISIBLE_VOLUME)], listed=[hidden])
    assert both["deprecated_in_catalog"][0]["replacement_guid"] == VISIBLE_VOLUME


def test_replacement_may_have_moved_to_another_panel_of_the_same_tab(store):
    store.add("comp_old", HIDDEN_VOLUME, name="RigidBody")
    report = store.audit(
        healthy=[_gh(VISIBLE_VOLUME, "RigidBody", "Kangaroo2", "Goals-6dof")],
        listed=[_gh(HIDDEN_VOLUME, "RigidBody", "Kangaroo2", "Goals", exposure=-1)],
    )
    assert report["deprecated_in_catalog"][0]["replacement_guid"] == VISIBLE_VOLUME


def test_no_replacement_is_guessed_between_two_equal_candidates(store):
    store.add("comp_hidden", HIDDEN_VOLUME)
    report = store.audit(
        healthy=[_gh(VISIBLE_VOLUME), _gh(KANGAROO_VOLUME)],
        listed=[_gh(HIDDEN_VOLUME, exposure=-1)],
    )
    assert report["deprecated_in_catalog"][0]["replacement_guid"] is None


def test_stale_link_to_an_unusable_replacement_is_dropped(store):
    store.add("comp_a", HIDDEN_VOLUME, deprecated=True, deprecated_by=VISIBLE_VOLUME)
    component_audit.update_catalog(store.audit(listed=[
        _gh(HIDDEN_VOLUME, exposure=-1), _gh(VISIBLE_VOLUME, exposure=-1)]))
    assert store.deprecation("comp_a") == {"deprecated": True, "deprecated_reason": "hidden"}


def test_link_to_a_replacement_from_an_unloaded_plugin_is_kept(store):
    store.add("comp_a", HIDDEN_VOLUME, deprecated=True, deprecated_by=KANGAROO_VOLUME)
    component_audit.update_catalog(store.audit(listed=[_gh(HIDDEN_VOLUME, exposure=-1)]))
    assert store.read("comp_a")["deprecated_by"] == KANGAROO_VOLUME


def test_components_missing_from_grasshopper_are_left_alone(store):
    store.add("comp_a", HIDDEN_VOLUME, deprecated=True, deprecated_by=VISIBLE_VOLUME)
    before = store.read("comp_a")
    assert component_audit.update_catalog(store.audit()) == 0
    assert store.read("comp_a") == before


@pytest.mark.parametrize("live", ["usable", "hidden"])
def test_deprecation_made_for_another_reason_is_left_alone(store, live):
    store.add("comp_a", HIDDEN_VOLUME, deprecated=True,
              deprecated_reason="shared_runtime_guid_collision", deprecated_by=VISIBLE_VOLUME)
    before = store.read("comp_a")
    report = store.audit(healthy=[_gh(HIDDEN_VOLUME)]) if live == "usable" else store.audit(
        listed=[_gh(HIDDEN_VOLUME, exposure=-1)])
    assert component_audit.update_catalog(report) == 0
    assert store.read("comp_a") == before


@pytest.mark.parametrize("reason", ["unknown", "hidden", "tertiary|quarantine", "quarternary|obscure"])
def test_reasons_written_by_earlier_audits_can_be_undone(store, reason):
    store.add("comp_a", VISIBLE_VOLUME, deprecated=True, deprecated_reason=reason)
    component_audit.update_catalog(store.audit(healthy=[_gh(VISIBLE_VOLUME)]))
    assert store.deprecation("comp_a") == {}


def test_older_plugin_listing_a_visible_component_does_not_deprecate_it(store):
    """Plug-ins before #700 list third- and fourth-row components as deprecated."""
    store.add("comp_visible", VISIBLE_VOLUME)
    store.add("comp_hidden", HIDDEN_VOLUME)
    report = store.audit(listed=[_gh(VISIBLE_VOLUME, exposure=16), _gh(HIDDEN_VOLUME, exposure=-1)])

    assert [d["guid"] for d in report["deprecated_in_catalog"]] == [HIDDEN_VOLUME]
    assert report["deprecated_in_catalog"][0]["replacement_guid"] == VISIBLE_VOLUME
    assert report["summary"]["gh_hidden"] == 1


def test_failed_component_fetch_stops_the_audit(monkeypatch):
    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {"success": False, "data": "SearchLibrary failed: boom"}

    monkeypatch.setattr(component_audit, "_resolve_base_url", lambda port=None: "http://test")
    monkeypatch.setattr(component_audit.httpx, "get", lambda *a, **k: Response())
    with pytest.raises(RuntimeError, match="boom"):
        component_audit.fetch_all_components()


def test_shipped_deprecated_notes_never_point_at_a_deprecated_note():
    notes_dir = Path(__file__).resolve().parents[2] / "knowledge" / "gh" / "notes"
    by_guid = {}
    for path in notes_dir.glob("comp_*.json"):
        note = json.loads(path.read_text(encoding="utf-8"))
        by_guid[note["type_data"].get("guid", "").lower()] = note

    chained = [
        note["note_id"] for note in by_guid.values()
        if note.get("deprecated")
        and by_guid.get((note.get("deprecated_by") or "").lower(), {}).get("deprecated")
    ]
    assert chained == []
