"""Ring 1 deterministic CI tests for Rook 2.0 Pillar 1 (`rook.reconcile`)."""

from __future__ import annotations

import json
import uuid
from pathlib import Path
from typing import Any

import duckdb
import pytest

from rook.reconcile import (
    IDENTITY_SOURCES,
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_FIELD_NOTE,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    CanonicalSnapshotRecord,
    LineageFrame,
    ShapeMetrics,
    TagMutationItem,
    apply_tag_mutations,
    encode_derived_from,
    is_valid_canonical_uuid,
    load_before_snapshot,
    load_local_snapshot,
    mint_canonical_uuid,
    reconcile_changes,
    save_local_snapshot,
)
from rook.reconcile.bipartite_pass import min_weight_assignment


def _uid(n: int) -> str:
    return f"00000000-0000-4000-8000-{n:012d}"


def _rec(
    cid: str,
    *,
    live_guid: str | None = None,
    bbox: tuple[float, float, float, float, float, float] = (0.0, 0.0, 0.0, 1.0, 1.0, 1.0),
    subsystem: str = "SW_ArrivalCanopy",
    role: str = "VaultRib",
    geometry_type: str = "Brep",
    layer_path: str = "Canopy::Ribs",
    field_note: str | None = None,
    user_strings: dict[str, str] | None = None,
    bake_object_guid: str | None = None,
    area: float | None = 10.0,
    volume: float | None = 1.0,
) -> CanonicalSnapshotRecord:
    us = dict(user_strings or {})
    if field_note is not None and KEY_FIELD_NOTE not in us:
        us[KEY_FIELD_NOTE] = field_note
    return CanonicalSnapshotRecord(
        canonical_id=cid,
        rhino_object_guid=live_guid or cid,
        geometry_type=geometry_type,
        layer_path=layer_path,
        shape=ShapeMetrics(
            bbox_min=(bbox[0], bbox[1], bbox[2]),
            bbox_max=(bbox[3], bbox[4], bbox[5]),
            area=area,
            volume=volume,
        ),
        subsystem=subsystem,
        role=role,
        field_note=us.get(KEY_FIELD_NOTE),
        user_strings=us,
        bake_object_guid=bake_object_guid,
    )


def test_identity_constants_and_bounded_derived_from() -> None:
    assert IDENTITY_SOURCES == frozenset(
        {
            "exact_uuid",
            "gh2_bake_slot",
            "command_lineage",
            "copy_mint",
            "bipartite_auto",
            "decision_auto",
            "human_confirmed",
            "new_mint",
        }
    )
    parents = [_uid(i) for i in range(1, 12)]
    encoded, truncated = encode_derived_from(parents)
    assert truncated is True
    decoded = json.loads(encoded)
    assert len(decoded) <= 8
    assert len(encoded.encode("utf-8")) <= 384
    assert all(is_valid_canonical_uuid(x) for x in decoded)
    assert not is_valid_canonical_uuid("00000000-0000-0000-0000-000000000000")
    assert not is_valid_canonical_uuid("00000000-0000-4000-8000-ABCDEF000001")


def test_pure_python_hungarian_solver_exact_rectangular() -> None:
    # 2x3 matrix: optimal is (0, 2) + (1, 0) = 2.0 + 1.0 = 3.0
    mat = [
        [10.0, 9.0, 2.0],
        [1.0, 8.0, 9.0],
    ]
    pairs = min_weight_assignment(mat)
    assert [(r, c) for r, c, _ in pairs] == [(0, 2), (1, 0)]
    assert sum(w for _, _, w in pairs) == pytest.approx(3.0)

    # 3x2 matrix: optimal is (0, 1) + (2, 0) = 1.0 + 2.0 = 3.0
    mat_t = [
        [9.0, 1.0],
        [8.0, 7.0],
        [2.0, 9.0],
    ]
    pairs_t = min_weight_assignment(mat_t)
    assert [(r, c) for r, c, _ in pairs_t] == [(0, 1), (2, 0)]
    assert sum(w for _, _, w in pairs_t) == pytest.approx(3.0)


def test_redline_case1_unchanged_zero_writes() -> None:
    c1, c2 = _uid(1), _uid(2)
    before = [
        _rec(c1, user_strings={KEY_CANONICAL_ID: c1, KEY_IDENTITY_SOURCE: "exact_uuid"}),
        _rec(c2, bbox=(5.0, 0.0, 0.0, 6.0, 1.0, 1.0)),
    ]
    after = [
        _rec(c1, user_strings={KEY_CANONICAL_ID: c1, KEY_IDENTITY_SOURCE: "exact_uuid"}),
        _rec(c2, bbox=(5.0, 0.0, 0.0, 6.0, 1.0, 1.0)),
    ]
    rep = reconcile_changes(before, after, epoch=2)
    assert len(rep.mutations) == 0
    assert set(rep.unchanged_ids) == {c1, c2}
    assert not rep.unresolved


def test_redline_case2_inplace_edit_preserves_uuid_and_zero_writes() -> None:
    c1 = _uid(10)
    before = [_rec(c1, bbox=(0.0, 0.0, 0.0, 1.0, 1.0, 1.0), field_note="Principal check")]
    after = [
        _rec(
            c1,
            bbox=(0.0, 0.0, 0.0, 1.0, 1.0, 3.0),
            user_strings={KEY_CANONICAL_ID: c1, KEY_FIELD_NOTE: "Principal check"},
        )
    ]
    rep = reconcile_changes(before, after, epoch=2)
    assert rep.mutations == []
    assert rep.matched[0].canonical_id == c1
    assert rep.matched[0].identity_source == "exact_uuid"


def test_redline_case3_explode_trim_join_and_boolean_union_via_pass2() -> None:
    c_rib = _uid(20)
    c_b1 = _uid(21)
    c_b2 = _uid(22)
    m_face1, m_face2, m_trimmed = _uid(201), _uid(202), _uid(203)
    new_rib_guid = _uid(204)
    union_guid = _uid(205)

    before = [
        _rec(c_rib, bbox=(0.0, 0.0, 0.0, 4.0, 0.4, 2.0), field_note="Pin base approved"),
        _rec(c_b1, bbox=(10.0, 0.0, 0.0, 12.0, 0.5, 0.5), role="BracingStrut"),
        _rec(c_b2, bbox=(11.5, 0.0, 0.0, 14.0, 0.5, 0.5), role="BracingStrut"),
    ]
    after = [
        _rec(new_rib_guid, live_guid=new_rib_guid, bbox=(0.0, 0.0, 0.0, 3.8, 0.4, 2.0)),
        _rec(union_guid, live_guid=union_guid, bbox=(10.0, 0.0, 0.0, 14.0, 0.5, 0.5), role="BracingStrut"),
    ]
    frames = [
        # Frame 1: _Explode rib -> 2 faces
        LineageFrame.from_json(
            {
                "seq": 1,
                "documentSerialNumber": 1,
                "source": "user",
                "commandName": "Explode",
                "deleted": [
                    {
                        "uuid": c_rib,
                        "geometryType": "Brep",
                        "bboxValid": True,
                        "bboxMin": [0, 0, 0],
                        "bboxMax": [4, 0.4, 2],
                    }
                ],
                "added": [
                    {"uuid": m_face1, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [2, 0.4, 2]},
                    {"uuid": m_face2, "geometryType": "Brep", "bboxValid": True, "bboxMin": [2, 0, 0], "bboxMax": [4, 0.4, 2]},
                ],
            }
        ),
        # Frame 2: _Trim face2 -> trimmed face2
        LineageFrame.from_json(
            {
                "seq": 2,
                "documentSerialNumber": 1,
                "source": "user",
                "commandName": "Trim",
                "deleted": [
                    {"uuid": m_face2, "geometryType": "Brep", "bboxValid": True, "bboxMin": [2, 0, 0], "bboxMax": [4, 0.4, 2]}
                ],
                "added": [
                    {"uuid": m_trimmed, "geometryType": "Brep", "bboxValid": True, "bboxMin": [2, 0, 0], "bboxMax": [3.8, 0.4, 2]}
                ],
            }
        ),
        # Frame 3: _Join face1 + trimmed -> new_rib_guid (1:1 over 3 commands)
        LineageFrame.from_json(
            {
                "seq": 3,
                "documentSerialNumber": 1,
                "source": "user",
                "commandName": "Join",
                "deleted": [
                    {"uuid": m_face1, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [2, 0.4, 2]},
                    {"uuid": m_trimmed, "geometryType": "Brep", "bboxValid": True, "bboxMin": [2, 0, 0], "bboxMax": [3.8, 0.4, 2]},
                ],
                "added": [
                    {"uuid": new_rib_guid, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [3.8, 0.4, 2]}
                ],
            }
        ),
        # Frame 4: _BooleanUnion c_b1 + c_b2 -> union_guid (N:1 merge)
        LineageFrame.from_json(
            {
                "seq": 4,
                "documentSerialNumber": 1,
                "source": "user",
                "commandName": "BooleanUnion",
                "deleted": [
                    {"uuid": c_b1, "geometryType": "Brep", "bboxValid": True, "bboxMin": [10, 0, 0], "bboxMax": [12, 0.5, 0.5]},
                    {"uuid": c_b2, "geometryType": "Brep", "bboxValid": True, "bboxMin": [11.5, 0, 0], "bboxMax": [14, 0.5, 0.5]},
                ],
                "added": [
                    {"uuid": union_guid, "geometryType": "Brep", "bboxValid": True, "bboxMin": [10, 0, 0], "bboxMax": [14, 0.5, 0.5]}
                ],
            }
        ),
    ]

    rep = reconcile_changes(before, after, frames, epoch=3)
    by_after = {m.after_uuid: m for m in rep.matched}
    assert by_after[new_rib_guid].canonical_id == c_rib
    assert by_after[new_rib_guid].identity_source == "command_lineage"
    assert by_after[new_rib_guid].carried_field_note == "Pin base approved"

    assert by_after[union_guid].canonical_id != c_b1
    assert by_after[union_guid].canonical_id != c_b2
    assert is_valid_canonical_uuid(by_after[union_guid].canonical_id)
    assert set(by_after[union_guid].derived_from) == {c_b1, c_b2}
    assert not rep.unresolved


def test_redline_case4_bay2_2to1_and_symmetric_shift_refused_with_shortlist() -> None:
    p1, p2 = _uid(30), _uid(31)
    merged_beam = _uid(32)
    before = [
        _rec(p1, bbox=(0.0, 0.0, 3.0, 2.5, 0.2, 3.2), role="CanopyPurlin"),
        _rec(p2, bbox=(2.5, 0.0, 3.0, 5.0, 0.2, 3.2), role="CanopyPurlin"),
    ]
    after = [
        _rec(merged_beam, bbox=(0.0, 0.0, 3.0, 5.0, 0.25, 3.25), role="CanopyPurlin"),
    ]
    # Cold start / no lineage -> Pass 3 must refuse guessing 1 winner on 2->1 component!
    rep = reconcile_changes(before, after, lineage_frames=(), epoch=2)
    assert len(rep.matched) == 0
    assert len(rep.unresolved) == 1
    cluster = rep.unresolved[0]
    assert merged_beam in cluster.after_uuids
    assert set(cluster.before_canonical_ids) == {p1, p2}
    assert len(cluster.shortlist[merged_beam]) == 2


def test_redline_case5_gh2_fallback_preserves_canonical_id() -> None:
    canon = _uid(40)
    prior_guid = _uid(41)
    recreated_guid = _uid(42)
    before = [_rec(canon, live_guid=prior_guid, field_note="Principal check")]
    after = [
        _rec(
            recreated_guid,
            live_guid=recreated_guid,
            user_strings={
                KEY_CANONICAL_ID: canon,
                KEY_IDENTITY_SOURCE: "gh2_bake_slot",
                KEY_FIELD_NOTE: "Principal check",
            },
        )
    ]
    rep = reconcile_changes(before, after, epoch=4)
    assert len(rep.mutations) == 0
    assert rep.matched[0].canonical_id == canon
    assert rep.matched[0].after_uuid == recreated_guid


def test_redline_case6_copy_duplicate_mints_new_id_and_isolates_field_note() -> None:
    orig_cid = _uid(50)
    clone_live = _uid(51)
    before = [
        _rec(
            orig_cid,
            live_guid=orig_cid,
            bbox=(0.0, 0.0, 0.0, 1.0, 1.0, 3.0),
            field_note="Principal approved pin-base detail",
        )
    ]
    after = [
        _rec(
            orig_cid,
            live_guid=orig_cid,
            bbox=(0.0, 0.0, 0.0, 1.0, 1.0, 3.0),
            user_strings={
                KEY_CANONICAL_ID: orig_cid,
                KEY_FIELD_NOTE: "Principal approved pin-base detail",
            },
        ),
        _rec(
            clone_live,
            live_guid=clone_live,
            bbox=(4.0, 0.0, 0.0, 5.0, 1.0, 3.0),
            user_strings={
                KEY_CANONICAL_ID: orig_cid,
                KEY_FIELD_NOTE: "Principal approved pin-base detail",
            },
        ),
    ]
    rep = reconcile_changes(before, after, epoch=5)
    assert rep.unchanged_ids == [orig_cid]
    assert len(rep.copy_minted) == 1
    cm = rep.copy_minted[0]
    assert cm.after_uuid == clone_live
    assert cm.canonical_id != orig_cid
    assert cm.identity_source == "copy_mint"
    assert cm.derived_from == (orig_cid,)
    assert cm.stripped_field_note is True

    assert len(rep.mutations) == 1
    mut = rep.mutations[0]
    assert mut.object_id == clone_live
    assert mut.user_strings[KEY_IDENTITY_SOURCE] == "copy_mint"
    assert mut.user_strings[KEY_IDENTITY_EPOCH] == "5"
    assert json.loads(mut.user_strings[KEY_DERIVED_FROM]) == [orig_cid]
    assert KEY_FIELD_NOTE in mut.delete_keys


def test_redline_case7_undo_filtered_and_cold_start_pass3_bipartite() -> None:
    c1, c2 = _uid(60), _uid(61)
    a1, a2 = _uid(62), _uid(63)
    # 1. Reverted frame must be ignored completely; distinct shifted boxes recover via Pass 3 cold start
    before = [
        _rec(c1, bbox=(0.0, 0.0, 0.0, 2.0, 1.0, 3.0), role="VaultRib"),
        _rec(c2, bbox=(20.0, 10.0, 0.0, 22.0, 11.0, 3.0), role="VaultRib"),
    ]
    after = [
        _rec(a1, live_guid=a1, bbox=(0.15, 0.0, 0.0, 2.15, 1.0, 3.0), role="VaultRib"),
        _rec(a2, live_guid=a2, bbox=(20.1, 10.0, 0.0, 22.1, 11.0, 3.0), role="VaultRib"),
    ]
    reverted_frame = LineageFrame.from_json(
        {
            "seq": 1,
            "documentSerialNumber": 1,
            "source": "user",
            "commandName": "Delete",
            "revertedByUndo": True,
            "deleted": [
                {"uuid": c1, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [2, 1, 3]},
                {"uuid": c2, "geometryType": "Brep", "bboxValid": True, "bboxMin": [20, 10, 0], "bboxMax": [22, 11, 3]},
            ],
            "added": [],
        }
    )

    rep = reconcile_changes(before, after, [reverted_frame], epoch=6)
    by_after = {m.after_uuid: m for m in rep.matched}
    assert by_after[a1].canonical_id == c1
    assert by_after[a1].identity_source == "bipartite_auto"
    assert by_after[a2].canonical_id == c2
    assert by_after[a2].identity_source == "bipartite_auto"
    assert not rep.unresolved


def test_baseline_tier1_parquet_suffix_and_tier2_atomic_json(tmp_path: Path) -> None:
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    c1 = _uid(70)
    recs = [_rec(c1, field_note="Local note")]
    save_local_snapshot(snap_path, recs, epoch=3, document_serial=9)
    loaded, meta = load_local_snapshot(snap_path)
    assert meta == {"epoch": 3, "documentSerialNumber": 9}
    assert len(loaded) == 1 and loaded[0].canonical_id == c1 and loaded[0].field_note == "Local note"

    # Build a valid Parquet bundle fixture cleanly via DuckDB to test Tier 1 suffix extraction
    bdir = tmp_path / "bundle_v4"
    bdir.mkdir(parents=True, exist_ok=True)

    def _w(name: str, ddl: str, rows: list[tuple]) -> Path:
        p = bdir / name
        conn = duckdb.connect(":memory:")
        try:
            conn.execute(ddl)
            if rows:
                ph = ", ".join("?" for _ in rows[0])
                conn.executemany(f"INSERT INTO t VALUES ({ph})", rows)
            conn.execute(f"COPY t TO '{p.resolve().as_posix()}' (FORMAT PARQUET)")
        finally:
            conn.close()
        return p

    obj_p = _w("v1.eav.objects.parquet", "CREATE TABLE t (object_index INTEGER, application_id VARCHAR)", [(0, c1)])
    paths_p = _w(
        "v1.eav.paths.parquet",
        "CREATE TABLE t (path_index INTEGER, path VARCHAR)",
        [(0, "properties.role"), (1, "properties.User Strings.field_note"), (2, "properties.subsystem")],
    )
    eav_p = _w(
        "v1.eav.eav.parquet",
        "CREATE TABLE t (object_index INTEGER, path_index INTEGER, value_string VARCHAR, value_double DOUBLE, value_boolean BOOLEAN, unit VARCHAR, internal_definition_name VARCHAR)",
        [(0, 0, "VaultRib", None, None, None, None), (0, 1, "Parquet note", None, None, None, None), (0, 2, "SW_Canopy", None, None, None, None)],
    )
    manifest = {
        "shards": [
            {"table": "objects", "path": str(obj_p)},
            {"table": "paths", "path": str(paths_p)},
            {"table": "eav", "path": str(eav_p)},
        ]
    }
    pq_recs, tier = load_before_snapshot(
        parquet_manifest=manifest, bundle_dir=bdir, local_snapshot_path=snap_path
    )
    assert tier == "speckle_parquet"
    assert len(pq_recs) == 1
    assert pq_recs[0].canonical_id == c1
    assert pq_recs[0].role == "VaultRib"
    assert pq_recs[0].subsystem == "SW_Canopy"
    assert pq_recs[0].field_note == "Parquet note"


def test_apply_tag_mutations_chunks_at_500() -> None:
    calls: list[dict[str, Any]] = []

    def fake_post(route: str, payload: dict[str, Any]) -> dict[str, Any]:
        assert route == "/usertext/object-set-batch"
        calls.append(payload)
        return {"updatedCount": len(payload["items"])}

    items = [
        TagMutationItem(object_id=_uid(i), user_strings={KEY_CANONICAL_ID: mint_canonical_uuid()})
        for i in range(1, 1051)
    ]
    resps = apply_tag_mutations(fake_post, document_serial=7, mutations=items)
    assert len(resps) == 3
    assert [len(c["items"]) for c in calls] == [500, 500, 50]
    assert all(c["documentSerialNumber"] == 7 for c in calls)


def test_p0_1_boolean_union_and_split_inheriting_rhino_canonical_id_route_to_pass2() -> None:
    c1, c2 = _uid(80), _uid(81)
    union_live = _uid(82)
    split_a, split_b = _uid(83), _uid(84)

    # Scenario A: _BooleanUnion output inherits parent c1's UserStrings (canonical_id + field_note)
    before_union = [
        _rec(c1, bbox=(0.0, 0.0, 0.0, 2.0, 1.0, 1.0), field_note="Verify weld"),
        _rec(c2, bbox=(1.5, 0.0, 0.0, 3.5, 1.0, 1.0)),
    ]
    after_union = [
        _rec(
            union_live,
            live_guid=union_live,
            bbox=(0.0, 0.0, 0.0, 3.5, 1.0, 1.0),
            user_strings={KEY_CANONICAL_ID: c1, KEY_FIELD_NOTE: "Verify weld"},
        )
    ]
    union_frame = LineageFrame.from_json(
        {
            "seq": 10,
            "documentSerialNumber": 1,
            "source": "mcp",
            "commandName": "BooleanUnion",
            "deleted": [
                {"uuid": c1, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [2, 1, 1]},
                {"uuid": c2, "geometryType": "Brep", "bboxValid": True, "bboxMin": [1.5, 0, 0], "bboxMax": [3.5, 1, 1]},
            ],
            "added": [
                {"uuid": union_live, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [3.5, 1, 1]},
            ],
        }
    )
    rep_union = reconcile_changes(before_union, after_union, [union_frame], epoch=2)
    assert rep_union.unchanged_ids == []
    assert len(rep_union.matched) == 1
    assert rep_union.matched[0].after_uuid == union_live
    assert rep_union.matched[0].identity_source == "command_lineage"
    assert set(rep_union.matched[0].derived_from) == {c1, c2}
    assert rep_union.removed_canonical_ids == []

    # Scenario B: _Split 1:N where BOTH halves inherit parent c1's canonical_id (must NOT classify as copy_mint)
    before_split = [_rec(c1, bbox=(0.0, 0.0, 0.0, 4.0, 1.0, 1.0))]
    after_split = [
        _rec(split_a, live_guid=split_a, bbox=(0.0, 0.0, 0.0, 2.0, 1.0, 1.0), user_strings={KEY_CANONICAL_ID: c1}),
        _rec(split_b, live_guid=split_b, bbox=(2.0, 0.0, 0.0, 4.0, 1.0, 1.0), user_strings={KEY_CANONICAL_ID: c1}),
    ]
    split_frame = LineageFrame.from_json(
        {
            "seq": 11,
            "documentSerialNumber": 1,
            "source": "user",
            "commandName": "Split",
            "deleted": [
                {"uuid": c1, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [4, 1, 1]},
            ],
            "added": [
                {"uuid": split_a, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [2, 1, 1]},
                {"uuid": split_b, "geometryType": "Brep", "bboxValid": True, "bboxMin": [2, 0, 0], "bboxMax": [4, 1, 1]},
            ],
        }
    )
    rep_split = reconcile_changes(before_split, after_split, [split_frame], epoch=3)
    assert rep_split.copy_minted == []
    assert len(rep_split.matched) == 2
    for m in rep_split.matched:
        assert m.identity_source == "command_lineage"
        assert m.derived_from == (c1,)


def test_p2_uppercase_canonical_id_normalized_and_guarded_in_pass1() -> None:
    upper_cid = "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE"
    lower_cid = upper_cid.lower()
    before = [_rec(lower_cid)]
    after = [_rec(lower_cid, user_strings={KEY_CANONICAL_ID: upper_cid})]
    rep = reconcile_changes(before, after, epoch=2)
    assert rep.unchanged_ids == []
    assert len(rep.mutations) == 1
    assert rep.mutations[0].user_strings[KEY_CANONICAL_ID] == lower_cid


def test_replaced_plus_overlapping_deleted_propagates_and_multi_note_merge_escalates() -> None:
    from rook.reconcile.lineage_pass import claimed_before_ids

    c1, c2, c3, c4 = _uid(90), _uid(91), _uid(92), _uid(93)
    res_rep = _uid(94)
    res_merge = _uid(95)

    # 1. frame.replaced (c1 -> res_rep) + overlapping frame.deleted (c2) combines both parents into derived_from
    before_rep = [
        _rec(c1, bbox=(0.0, 0.0, 0.0, 3.0, 1.0, 1.0)),
        _rec(c2, bbox=(1.0, 0.0, 0.0, 2.0, 1.0, 1.0)),
    ]
    after_rep = [
        _rec(res_rep, live_guid=res_rep, bbox=(0.0, 0.0, 0.0, 3.0, 1.0, 1.0)),
    ]
    rep_frame = LineageFrame.from_json(
        {
            "seq": 20,
            "documentSerialNumber": 1,
            "source": "mcp",
            "commandName": "BooleanDifference",
            "replaced": [
                {
                    "oldObject": {"uuid": c1, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [3, 1, 1]},
                    "newObject": {"uuid": res_rep, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [3, 1, 1]},
                }
            ],
            "deleted": [
                {"uuid": c2, "geometryType": "Brep", "bboxValid": True, "bboxMin": [1, 0, 0], "bboxMax": [2, 1, 1]},
            ],
        }
    )
    out_rep = reconcile_changes(before_rep, after_rep, [rep_frame], epoch=2)
    assert out_rep.unresolved == []
    assert out_rep.removed_canonical_ids == []
    assert len(out_rep.matched) == 1
    assert set(out_rep.matched[0].derived_from) == {c1, c2}
    assert claimed_before_ids(out_rep.matched) == {c1, c2}

    # 2. Same-frame N:1 merge where >=2 parents carry distinct non-empty field_notes escalates explicitly
    before_notes = [
        _rec(c3, bbox=(0.0, 0.0, 0.0, 2.0, 1.0, 1.0), field_note="Inspect weld A"),
        _rec(c4, bbox=(1.5, 0.0, 0.0, 3.5, 1.0, 1.0), field_note="Inspect weld B"),
    ]
    after_notes = [
        _rec(res_merge, live_guid=res_merge, bbox=(0.0, 0.0, 0.0, 3.5, 1.0, 1.0)),
    ]
    merge_frame = LineageFrame.from_json(
        {
            "seq": 21,
            "documentSerialNumber": 1,
            "source": "user",
            "commandName": "BooleanUnion",
            "deleted": [
                {"uuid": c3, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [2, 1, 1]},
                {"uuid": c4, "geometryType": "Brep", "bboxValid": True, "bboxMin": [1.5, 0, 0], "bboxMax": [3.5, 1, 1]},
            ],
            "added": [
                {"uuid": res_merge, "geometryType": "Brep", "bboxValid": True, "bboxMin": [0, 0, 0], "bboxMax": [3.5, 1, 1]},
            ],
        }
    )
    out_notes = reconcile_changes(before_notes, after_notes, [merge_frame], epoch=2)
    assert out_notes.matched == []
    assert out_notes.new_minted == []
    assert out_notes.removed_canonical_ids == []
    assert len(out_notes.unresolved) == 1
    assert out_notes.unresolved[0].reason == "lineage_merge_field_note_conflict"
    assert set(out_notes.unresolved[0].before_canonical_ids) == {c3, c4}
    assert len(out_notes.unresolved[0].shortlist[res_merge]) == 2


