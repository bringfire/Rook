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
OTHER_HIDDEN = "00000000-0000-0000-0000-00000000000f"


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
        self.bundled = root / "bundled"
        self.bundled.mkdir()
        self.tiered = {}
        monkeypatch.setattr(component_audit, "BUNDLED_NOTES_DIR", self.bundled)
        monkeypatch.setattr(component_audit, "NOTES_WRITE_DIR", self.notes)
        monkeypatch.setattr(component_audit, "TIERED_PATH", root / "tiered.json")
        monkeypatch.setattr(component_audit, "_resolve_base_url", lambda port=None: "http://test")

    def add(self, note_id, guid, name="Volume", bundled=False, **fields):
        self.tiered[guid] = {"name": name}
        note = {"note_id": note_id, "name": name, "type_data": {"guid": guid}, **fields}
        folder = self.bundled if bundled else self.notes
        (folder / f"{note_id}.json").write_text(json.dumps(note), encoding="utf-8")

    def read(self, note_id):
        return json.loads((self.notes / f"{note_id}.json").read_text(encoding="utf-8"))

    def deprecation(self, note_id):
        return {k: v for k, v in self.read(note_id).items() if k.startswith("deprecated")}

    def audit(self, *, healthy=(), listed=()):
        (self.root / "tiered.json").write_text(
            json.dumps({"components": self.tiered}), encoding="utf-8")
        # Every Grasshopper has hidden components; without one the audit refuses.
        listed = [*listed, _gh(OTHER_HIDDEN, "Other", exposure=-1)]
        # The plug-in's ordinary list carries neither field.
        healthy = [{k: v for k, v in c.items() if k not in ("obsolete", "exposure")} for c in healthy]
        self.monkeypatch.setattr(component_audit, "fetch_all_components", lambda base: healthy)
        self.monkeypatch.setattr(component_audit, "fetch_audit", lambda base: {"components": listed})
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


def test_replacement_is_not_a_same_name_component_on_another_panel(store):
    """Rhino > Params "Object Linetype" is a parameter; Rhino > Objects has a component."""
    store.add("comp_param", HIDDEN_VOLUME, name="Object Linetype")
    report = store.audit(
        healthy=[_gh(VISIBLE_VOLUME, "Object Linetype", "Rhino", "Objects")],
        listed=[_gh(HIDDEN_VOLUME, "Object Linetype", "Rhino", "Params", exposure=-1)],
    )
    assert report["deprecated_in_catalog"][0]["replacement_guid"] is None


@pytest.mark.parametrize("missing", [None, ""])
def test_unknown_panels_do_not_count_as_the_same_panel(store, missing):
    store.add("comp_hidden", HIDDEN_VOLUME)
    report = store.audit(
        healthy=[_gh(VISIBLE_VOLUME, category=missing, sub=missing)],
        listed=[_gh(HIDDEN_VOLUME, category=missing, sub=missing, exposure=-1)],
    )
    assert report["deprecated_in_catalog"][0]["replacement_guid"] is None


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
    assert report["summary"]["gh_hidden"] == 2


@pytest.mark.parametrize("answer, message", [
    ({"success": False, "data": "SearchLibrary failed: boom"}, "boom"),
    ({"success": True, "data": {"components": [], "truncated": True}}, "incomplete"),
    ({"success": True, "data": {"components": [_gh(VISIBLE_VOLUME)], "truncated": True}}, "incomplete"),
])
def test_failed_or_cut_off_component_list_stops_the_audit(monkeypatch, answer, message):
    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return answer

    monkeypatch.setattr(component_audit.httpx, "get", lambda *a, **k: Response())
    with pytest.raises(RuntimeError, match=message):
        component_audit.fetch_all_components("http://test")


def _audit_raw(store, *, healthy=(), listed=()):
    """Run the audit on exactly these answers."""
    store.audit()
    store.monkeypatch.setattr(component_audit, "fetch_all_components", lambda base: list(healthy))
    store.monkeypatch.setattr(component_audit, "fetch_audit", lambda base: {"components": list(listed)})
    return component_audit.run_audit()


def test_plugin_that_cannot_see_hidden_components_is_refused(store):
    """The first plug-ins report exposure 0 throughout and list hidden components as usable."""
    store.add("comp_hidden", HIDDEN_VOLUME, deprecated=True, deprecated_reason="hidden")
    with pytest.raises(RuntimeError, match="hidden"):
        _audit_raw(store, healthy=[_gh(HIDDEN_VOLUME)],
                   listed=[_gh(KANGAROO_VOLUME, exposure=0, obsolete=True)])


@pytest.mark.parametrize("field", ["obsolete", "exposure"])
def test_incomplete_audit_record_is_refused(store, field):
    record = _gh(VISIBLE_VOLUME)
    del record[field]
    with pytest.raises(RuntimeError, match=field):
        _audit_raw(store, listed=[record, _gh(OTHER_HIDDEN, exposure=-1)])


def test_component_in_both_answers_counts_as_unusable(store):
    store.add("comp_hidden", HIDDEN_VOLUME, deprecated=True, deprecated_reason="hidden")
    report = store.audit(healthy=[_gh(HIDDEN_VOLUME)], listed=[_gh(HIDDEN_VOLUME, exposure=-1)])
    assert report["wrongly_deprecated"] == []
    assert report["deprecated_in_catalog"][0]["replacement_guid"] is None


def test_both_answers_come_from_the_same_rhino(store):
    store.audit()  # sets up the tiered file
    store.monkeypatch.undo()
    asked = []

    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {"success": True, "data": {"components": [_gh(OTHER_HIDDEN, exposure=-1)]}}

    hosts = iter(["http://first", "http://second", "http://third"])
    store.monkeypatch.setattr(component_audit, "get_rhino_host", lambda: next(hosts))
    store.monkeypatch.setattr(component_audit.httpx, "get",
                              lambda url, **kwargs: asked.append(url) or Response())
    component_audit.run_audit()
    assert asked == ["http://first/gh/library"] * 2


def test_bundled_notes_are_audited_and_changes_go_to_the_writable_copy(store):
    store.add("comp_visible", VISIBLE_VOLUME, bundled=True, deprecated=True)
    component_audit.update_catalog(store.audit(healthy=[_gh(VISIBLE_VOLUME)]))

    assert store.deprecation("comp_visible") == {}
    assert json.loads((store.bundled / "comp_visible.json").read_text())["deprecated"] is True
    assert store.audit(healthy=[_gh(VISIBLE_VOLUME)])["wrongly_deprecated"] == []


def test_bundled_notes_are_audited_beside_writable_ones(store):
    store.add("comp_bundled", VISIBLE_VOLUME, bundled=True, deprecated=True)
    store.add("comp_writable", KANGAROO_VOLUME)
    report = store.audit(healthy=[_gh(VISIBLE_VOLUME), _gh(KANGAROO_VOLUME)])
    assert [w["guid"] for w in report["wrongly_deprecated"]] == [VISIBLE_VOLUME]


def test_unreadable_writable_note_falls_back_to_the_bundled_one(store):
    store.add("comp_a", HIDDEN_VOLUME)
    store.add("comp_b", VISIBLE_VOLUME, bundled=True, deprecated=True,
              deprecated_reason="by hand", deprecated_by=HIDDEN_VOLUME)
    (store.notes / "comp_b.json").write_text('{"note_id": "comp_b", ', encoding="utf-8")
    component_audit.update_catalog(store.audit(
        healthy=[_gh(VISIBLE_VOLUME)], listed=[_gh(HIDDEN_VOLUME, exposure=-1)]))
    assert store.deprecation("comp_a") == {"deprecated": True, "deprecated_reason": "hidden"}


def test_component_notes_made_by_repair_mode_are_updated(store):
    store.add("repair_224f7648", HIDDEN_VOLUME)
    component_audit.update_catalog(store.audit(listed=[_gh(HIDDEN_VOLUME, exposure=-1)]))
    assert store.read("repair_224f7648")["deprecated"] is True


def test_every_note_for_the_same_component_is_updated(store):
    """A repair note can stand beside the original once that is back."""
    store.add("comp_a", HIDDEN_VOLUME)
    store.add("repair_a", HIDDEN_VOLUME)
    store.add("comp_b", VISIBLE_VOLUME, deprecated=True, deprecated_by=HIDDEN_VOLUME)
    store.add("repair_b", VISIBLE_VOLUME)
    live = dict(healthy=[_gh(VISIBLE_VOLUME)], listed=[_gh(HIDDEN_VOLUME, exposure=-1)])

    assert component_audit.update_catalog(store.audit(**live)) == 3
    assert store.deprecation("comp_b") == store.deprecation("repair_b") == {}
    for note_id in ("comp_a", "repair_a"):
        assert store.read(note_id)["deprecated_by"] == VISIBLE_VOLUME
    assert component_audit.update_catalog(store.audit(**live)) == 0


@pytest.mark.parametrize("by_hand", ["comp_b", "repair_b"])
def test_one_manual_deprecation_is_enough_to_rule_out_a_replacement(store, by_hand):
    store.add("comp_a", HIDDEN_VOLUME)
    for note_id in ("comp_b", "repair_b"):
        fields = {"deprecated": True, "deprecated_reason": "by hand"} if note_id == by_hand else {}
        store.add(note_id, VISIBLE_VOLUME, **fields)
    component_audit.update_catalog(store.audit(
        healthy=[_gh(VISIBLE_VOLUME)], listed=[_gh(HIDDEN_VOLUME, exposure=-1)]))
    assert "deprecated_by" not in store.read("comp_a")
    assert store.read(by_hand)["deprecated_reason"] == "by hand"


def test_existing_link_to_another_panel_of_the_same_tab_is_kept(store):
    store.add("comp_old", HIDDEN_VOLUME, name="RigidBody", deprecated=True, deprecated_by=VISIBLE_VOLUME)
    component_audit.update_catalog(store.audit(
        healthy=[_gh(VISIBLE_VOLUME, "RigidBody", "Kangaroo2", "Goals-6dof")],
        listed=[_gh(HIDDEN_VOLUME, "RigidBody", "Kangaroo2", "Goals", exposure=-1)]))
    assert store.read("comp_old")["deprecated_by"] == VISIBLE_VOLUME


def test_link_to_a_usable_but_unrelated_component_is_dropped(store):
    store.add("comp_hidden", HIDDEN_VOLUME, deprecated=True, deprecated_by=KANGAROO_VOLUME)
    component_audit.update_catalog(store.audit(
        healthy=[_gh(KANGAROO_VOLUME, category="Kangaroo2", sub="Goals-Mesh")],
        listed=[_gh(HIDDEN_VOLUME, exposure=-1)]))
    assert store.deprecation("comp_hidden") == {"deprecated": True, "deprecated_reason": "hidden"}


@pytest.mark.parametrize("target_is_loaded", [True, False])
def test_replacement_is_never_a_note_that_stays_deprecated(store, target_is_loaded):
    store.add("comp_a", HIDDEN_VOLUME, deprecated=True, deprecated_by=VISIBLE_VOLUME)
    store.add("comp_b", VISIBLE_VOLUME, deprecated=True, deprecated_by=HIDDEN_VOLUME,
              deprecated_reason="shared_runtime_guid_collision")
    component_audit.update_catalog(store.audit(
        healthy=[_gh(VISIBLE_VOLUME)] if target_is_loaded else [],
        listed=[_gh(HIDDEN_VOLUME, exposure=-1)]))
    assert "deprecated_by" not in store.read("comp_a")


@pytest.mark.parametrize("fields", [{"deprecated_reason": ["hidden"]}, {"deprecated_by": 42}])
@pytest.mark.parametrize("exposure", [-1, 8])
def test_malformed_deprecation_fields_do_not_stop_the_audit(store, fields, exposure):
    store.add("comp_a", HIDDEN_VOLUME, deprecated=True, **fields)
    component_audit.update_catalog(store.audit(listed=[_gh(HIDDEN_VOLUME, exposure=exposure)]))


def test_manual_deprecation_made_after_the_report_is_kept(store):
    store.add("comp_a", VISIBLE_VOLUME, deprecated=True)
    report = store.audit(healthy=[_gh(VISIBLE_VOLUME)])
    store.add("comp_a", VISIBLE_VOLUME, deprecated=True, deprecated_reason="by hand")
    assert component_audit.update_catalog(report) == 0


def test_replacement_deprecated_by_hand_after_the_report_is_not_used(store):
    store.add("comp_a", HIDDEN_VOLUME)
    store.add("comp_b", VISIBLE_VOLUME, deprecated=True, deprecated_by=HIDDEN_VOLUME)
    report = store.audit(healthy=[_gh(VISIBLE_VOLUME)], listed=[_gh(HIDDEN_VOLUME, exposure=-1)])
    store.add("comp_b", VISIBLE_VOLUME, deprecated=True, deprecated_by=HIDDEN_VOLUME,
              deprecated_reason="by hand")
    component_audit.update_catalog(report)
    assert store.deprecation("comp_a") == {"deprecated": True, "deprecated_reason": "hidden"}


def test_note_that_changed_component_after_the_report_is_left_alone(store):
    store.add("comp_a", VISIBLE_VOLUME, deprecated=True)
    report = store.audit(healthy=[_gh(VISIBLE_VOLUME)])
    store.add("comp_a", KANGAROO_VOLUME, deprecated=True)
    assert component_audit.update_catalog(report) == 0


SHIPPED_NOTES = Path(__file__).resolve().parents[2] / "knowledge" / "gh" / "notes"


def _shipped(note_id):
    return json.loads((SHIPPED_NOTES / f"{note_id}.json").read_text(encoding="utf-8"))


@pytest.mark.parametrize("usable, hidden", [
    ("comp_84222c76", ["comp_fb5339bc"]),                   # Volume
    ("comp_9cc0adac", ["comp_d2a1e0b8"]),                   # Clean Tree
    ("comp_721292da", ["comp_07a34b21"]),                   # CyclicQuad
    ("comp_bb62e1bd", ["comp_ec557765"]),                   # SoapFilm
    ("comp_ab89f681", ["comp_a575c692", "comp_fc845a73"]),  # Grab
    ("comp_6059f3dc", []),                                  # Construct Domain², four numbers
    ("comp_c3eb8fee", []),                                  # Integer
])
def test_shipped_notes_prefer_the_usable_component(usable, hidden):
    note = _shipped(usable)
    assert not note.get("deprecated")
    for note_id in hidden:
        old = _shipped(note_id)
        assert old["deprecated"] is True
        assert old["deprecated_by"] == note["type_data"]["guid"]


def test_shipped_deprecated_notes_never_point_at_a_deprecated_note():
    by_guid = {}
    for path in SHIPPED_NOTES.glob("comp_*.json"):
        note = json.loads(path.read_text(encoding="utf-8"))
        by_guid[note["type_data"].get("guid", "").lower()] = note

    chained = [
        note["note_id"] for note in by_guid.values()
        if note.get("deprecated")
        and by_guid.get((note.get("deprecated_by") or "").lower(), {}).get("deprecated")
    ]
    assert chained == []
