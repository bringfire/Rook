"""Live Rhino 9 end-to-end verification for Slice 3 Phase 3.4 (GraphRoots & Provenance)."""

from __future__ import annotations

import asyncio
import json
import os
import shutil
import sqlite3
import sys
import traceback
import uuid
from contextlib import closing
from pathlib import Path
from typing import Any
from unittest.mock import patch

import httpx

REPO_ROOT = Path(r"c:\repos\Rook-gh2")
MCP_SRC = REPO_ROOT / "mcp_server" / "src"
if str(MCP_SRC) not in sys.path:
    sys.path.insert(0, str(MCP_SRC))

from rook import bridge, server, targeting  # noqa: E402
from rook.gh2_graphroots import ledger, validator  # noqa: E402

OUT_DIR = REPO_ROOT / "artifacts" / "rhino9-gh2" / "phase_3"
SCRATCH_DIR = OUT_DIR / "scratch"
OUT_DIR.mkdir(parents=True, exist_ok=True)
SCRATCH_DIR.mkdir(parents=True, exist_ok=True)

FIXTURES_DIR = REPO_ROOT / "gh2" / "contracts" / "graphroots-vectors" / "fixtures"
TOPO_GHZ = FIXTURES_DIR / "phase3_topology.ghz"
SHARED_GHZ = FIXTURES_DIR / "phase3_shared_clusters.ghz"
HEADERS = {"X-Rook-Client": "rook-mcp"}


def parse_tool_result(res: Any) -> tuple[bool, dict[str, Any]]:
    text = res[0].text
    if text.startswith("Error: "):
        return False, json.loads(text[len("Error: ") :])
    return True, json.loads(text)


async def call_mcp(
    name: str,
    args: dict[str, Any] | None = None,
    *,
    session: str | None = None,
) -> tuple[bool, dict[str, Any]]:
    payload = dict(args or {})
    if session is not None:
        payload["session"] = session
    res = await server.call_tool(name, payload)
    return parse_tool_result(res)


async def rhino_exec(code: str, *, session: str) -> dict[str, Any]:
    ok, res = await call_mcp("rhino_execute", {"code": code}, session=session)
    assert ok, f"rhino_execute failed: {res}"
    return res


async def find_io_id(query: str, type_substr: str, *, session: str) -> str:
    ok, lib = await call_mcp("gh2_library", {"query": query, "max_bytes": 65536}, session=session)
    assert ok and lib.get("items"), f"gh2_library failed for {query}: {lib}"
    for it in lib["items"]:
        if type_substr in (it.get("typeFullName") or "") or type_substr == (it.get("name") or ""):
            return it["ioId"]
    raise AssertionError(f"Could not find {type_substr} in gh2_library(query={query!r})")


async def safe_close_doc(doc_id: str | None, *, session: str) -> None:
    if not doc_id:
        return
    try:
        ok, snap = await call_mcp("gh2_snapshot", {"doc_identity": doc_id}, session=session)
        if not ok:
            return
        await call_mcp(
            "gh2_document",
            {
                "action": "close",
                "doc_identity": doc_id,
                "expected_epoch": snap["epoch"],
                "discard_unsaved": True,
            },
            session=session,
        )
    except Exception:
        pass


def _archive_projection(snap: dict[str, Any]) -> dict[str, Any]:
    root_doc = next(d for d in snap["documents"] if d.get("isNested") is not True)
    nodes = {
        n["nodeId"]: {
            "kind": n["kind"],
            "typeId": n["typeId"],
            "locked": n.get("locked"),
            "hidden": (n.get("extensions") or {}).get("gh2.hidden"),
            "source": n.get("source"),
            "language": n.get("language"),
            "clusterVersionId": (n.get("extensions") or {}).get("gh.clusterVersionId"),
        }
        for n in snap["nodes"]
    }
    ports = {
        p["portId"]: {
            "nodeId": p["nodeId"],
            "direction": p["direction"],
            "access": p.get("access"),
        }
        for p in snap["ports"]
    }
    edges = {
        (e["sourcePortId"], e["targetPortId"]): (e.get("extensions") or {}).get("gh2.wireOrder")
        for e in snap["edges"]
    }
    groups = {(gm["groupNodeId"], gm["memberNodeId"]) for gm in snap["groupMemberships"]}
    nests = {
        (ne["parentDocumentId"], ne["parentVersionId"], ne["childDocumentId"], ne["childVersionId"])
        for ne in snap["nests"]
    }
    return {
        "documentId": root_doc["documentId"],
        "versionId": root_doc["versionId"],
        "versionBasis": (root_doc.get("extensions") or {}).get("gh2.versionBasis"),
        "fileSha256": (root_doc.get("extensions") or {}).get("gh2.fileSha256"),
        "nodes": nodes,
        "ports": ports,
        "edges": edges,
        "groups": sorted(groups),
        "nests": sorted(nests),
    }


async def main() -> None:
    os.environ["ROOK_MCP_TOOL_PROFILE"] = "full"
    data_dir = ledger.provenance_db_path().parent
    insts = bridge.discover_instances()
    r9 = next((i for i in insts if int(i.get("rhinoMajorVersion") or 0) >= 9), None)
    r8 = next((i for i in insts if int(i.get("rhinoMajorVersion") or 0) == 8), None)
    assert r9 is not None, f"Rhino 9 instance required; discovered={insts}"
    r9_session = f"rhino-{r9['processId']}"

    report: dict[str, Any] = {
        "r9Session": r9_session,
        "r9Port": r9.get("port"),
        "r8Pid": r8.get("processId") if r8 else None,
        "r8Port": r8.get("port") if r8 else None,
        "dataDir": str(data_dir),
        "checks": {},
    }

    opened_docs: list[str] = []
    cleanup_rhino_ids: list[str] = []

    try:
        # ------------------------------------------------------------------
        # 1. Rhino 8 Route Invariance & Multi-Rhino Ambiguity Refusal
        # ------------------------------------------------------------------
        r8_checks: dict[str, Any] = {"liveRhino8Present": r8 is not None}
        if r8 is not None:
            r8_port = int(r8["port"])
            async with bridge.native_client(timeout=5.0) as client:
                snap_r8 = await client.post(
                    f"http://127.0.0.1:{r8_port}/gh2/graphroots-snapshot",
                    json={},
                )
                prov_r8 = await client.post(
                    f"http://127.0.0.1:{r8_port}/gh2/provenance-check",
                    json={"action": "verify_objects"},
                )
                caps_r8 = await client.get(
                    f"http://127.0.0.1:{r8_port}/capabilities",
                )
            assert snap_r8.status_code == 404, f"Expected 404 from Rhino 8 snapshot route, got {snap_r8.status_code}"
            assert prov_r8.status_code == 404, f"Expected 404 from Rhino 8 provenance route, got {prov_r8.status_code}"
            caps_json = caps_r8.json() if caps_r8.status_code == 200 else {}
            r8_domains = {d.get("domainId"): d for d in (caps_json.get("domains") or []) if isinstance(d, dict)}
            assert r8_domains.get("gh2.bridge", {}).get("ready") is not True, f"Rhino 8 advertised gh2.bridge: {r8_domains}"
            r8_checks["snapshotStatus"] = snap_r8.status_code
            r8_checks["provenanceStatus"] = prov_r8.status_code
            r8_checks["gh2BridgeReady"] = r8_domains.get("gh2.bridge", {}).get("ready")

        # Multi-Rhino ambiguity refusal (use live dual discovery when Rhino 8 + 9 both running,
        # or explicit synthetic two-instance check if Rhino 8 weren't running)
        multi_instances = insts if len(insts) >= 2 else [
            r9,
            {
                "processId": 999998,
                "port": 19998,
                "rhinoMajorVersion": 8,
                "capabilities": {"v": 1},
                "hostGenerationId": "synthetic-r8",
            },
        ]
        with patch.object(targeting, "discover_instances", return_value=multi_instances):
            ok_amb_snap, err_amb_snap = await call_mcp(
                "gh2_graphroots_snapshot",
                {"doc_identity": str(uuid.uuid4())},
            )
            assert not ok_amb_snap and err_amb_snap.get("error") == "multiple_rhino_instances", (
                f"Expected multiple_rhino_instances on unselected gh2_graphroots_snapshot, got {err_amb_snap}"
            )
            ok_amb_prov, err_amb_prov = await call_mcp(
                "gh2_provenance",
                {
                    "action": "check_staleness",
                    "rhino_object_ids": [str(uuid.uuid4())],
                    "verify_live": True,
                },
            )
            assert not ok_amb_prov and err_amb_prov.get("error") == "multiple_rhino_instances", (
                f"Expected multiple_rhino_instances on unselected gh2_provenance, got {err_amb_prov}"
            )
        r8_checks["multiRhinoSnapshotRefusal"] = err_amb_snap.get("error")
        r8_checks["multiRhinoProvenanceRefusal"] = err_amb_prov.get("error")
        report["checks"]["rhino8_isolation_and_multi_refusal"] = r8_checks

        # ------------------------------------------------------------------
        # 2. Live vs Offline GraphRoots Snapshot Parity (topology + shared clusters)
        # ------------------------------------------------------------------
        ok_open_t, res_open_t = await call_mcp(
            "gh2_document",
            {"action": "open", "path": str(TOPO_GHZ)},
            session=r9_session,
        )
        assert ok_open_t, f"Failed to open {TOPO_GHZ}: {res_open_t}"
        topo_doc_id = res_open_t["docIdentity"]
        opened_docs.append(topo_doc_id)

        ok_live_t, live_t = await call_mcp(
            "gh2_graphroots_snapshot",
            {"doc_identity": topo_doc_id},
            session=r9_session,
        )
        assert ok_live_t, f"Live snapshot failed for topology: {live_t}"
        ok_off_t, off_t = await call_mcp(
            "gh2_graphroots_snapshot",
            {"path": str(TOPO_GHZ)},
        )
        assert ok_off_t, f"Offline snapshot failed for topology: {off_t}"

        validator.ImportSnapshotValidator.validate(live_t["snapshot"])
        validator.ImportSnapshotValidator.validate(off_t["snapshot"])

        live_t_proj = _archive_projection(live_t["snapshot"])
        off_t_proj = _archive_projection(off_t["snapshot"])
        live_t_root = next(d for d in live_t["snapshot"]["documents"] if d.get("isNested") is not True)
        off_t_root = next(d for d in off_t["snapshot"]["documents"] if d.get("isNested") is not True)
        assert uuid.UUID(live_t["docIdentity"]) and off_t["docIdentity"] == off_t["versionId"]
        assert live_t_root["documentId"] == off_t_root["documentId"] == live_t["versionId"] == off_t["versionId"]
        assert live_t_proj == off_t_proj, f"Live vs offline topology mismatch!\nlive={live_t_proj}\noff={off_t_proj}"
        assert len(live_t["snapshot"]["nodes"]) == 14
        assert len(live_t["snapshot"]["edges"]) >= 4

        await safe_close_doc(topo_doc_id, session=r9_session)
        opened_docs.remove(topo_doc_id)

        ok_open_s, res_open_s = await call_mcp(
            "gh2_document",
            {"action": "open", "path": str(SHARED_GHZ)},
            session=r9_session,
        )
        assert ok_open_s, f"Failed to open {SHARED_GHZ}: {res_open_s}"
        shared_doc_id = res_open_s["docIdentity"]
        opened_docs.append(shared_doc_id)

        ok_live_s, live_s = await call_mcp(
            "gh2_graphroots_snapshot",
            {"doc_identity": shared_doc_id},
            session=r9_session,
        )
        assert ok_live_s, f"Live snapshot failed for shared clusters: {live_s}"
        ok_off_s, off_s = await call_mcp(
            "gh2_graphroots_snapshot",
            {"path": str(SHARED_GHZ)},
        )
        assert ok_off_s, f"Offline snapshot failed for shared clusters: {off_s}"

        validator.ImportSnapshotValidator.validate(live_s["snapshot"])
        validator.ImportSnapshotValidator.validate(off_s["snapshot"])

        for label, s_wrap in (("live", live_s), ("offline", off_s)):
            snap = s_wrap["snapshot"]
            nested_docs = [d for d in snap["documents"] if d.get("isNested") is True]
            assert len(nested_docs) == 1, f"{label}: expected 1 deduplicated nested child doc, got {len(nested_docs)}"
            clusters = [n for n in snap["nodes"] if n["kind"] == "Cluster"]
            assert len(clusters) == 2, f"{label}: expected 2 Cluster nodes, got {len(clusters)}"
            cvers = {c["extensions"].get("gh.clusterVersionId") for c in clusters}
            assert cvers == {nested_docs[0]["versionId"]}, f"{label}: cluster version mismatch {cvers} vs {nested_docs[0]['versionId']}"
            assert all(c["extensions"].get("gh.clusterParamMap") for c in clusters), f"{label}: missing gh.clusterParamMap"
            boundary_edges = [
                e for e in snap["edges"]
                if (e.get("extensions") or {}).get("gh.clusterSourcePortId")
                or (e.get("extensions") or {}).get("gh.clusterTargetPortId")
            ]
            assert boundary_edges, f"{label}: expected boundary-crossing cluster edges"
            assert len(snap["nests"]) == 1, f"{label}: expected 1 deduplicated Nest entry, got {snap['nests']}"

        live_s_root = next(d for d in live_s["snapshot"]["documents"] if d.get("isNested") is not True)
        off_s_root = next(d for d in off_s["snapshot"]["documents"] if d.get("isNested") is not True)
        assert live_s_root["documentId"] == off_s_root["documentId"] == live_s_root["versionId"] == off_s_root["versionId"]
        live_s_child = next(d for d in live_s["snapshot"]["documents"] if d.get("isNested") is True)
        off_s_child = next(d for d in off_s["snapshot"]["documents"] if d.get("isNested") is True)
        assert live_s_child["documentId"] == off_s_child["documentId"] == live_s_child["versionId"] == off_s_child["versionId"]
        live_clusters = sorted([n for n in live_s["snapshot"]["nodes"] if n["kind"] == "Cluster"], key=lambda n: n["nodeId"])
        off_clusters = sorted([n for n in off_s["snapshot"]["nodes"] if n["kind"] == "Cluster"], key=lambda n: n["nodeId"])
        assert [c["extensions"]["gh.clusterVersionId"] for c in live_clusters] == [c["extensions"]["gh.clusterVersionId"] for c in off_clusters]
        assert [c["extensions"]["gh.clusterParamMap"] for c in live_clusters] == [c["extensions"]["gh.clusterParamMap"] for c in off_clusters]
        assert live_s["snapshot"]["nests"] == off_s["snapshot"]["nests"]

        await safe_close_doc(shared_doc_id, session=r9_session)
        opened_docs.remove(shared_doc_id)

        report["checks"]["live_vs_offline_parity"] = {
            "topologyNodeCount": len(live_t["snapshot"]["nodes"]),
            "topologyEdgeCount": len(live_t["snapshot"]["edges"]),
            "topologyRootVersionId": live_t["versionId"],
            "sharedClusterLiveChildDocs": len([d for d in live_s["snapshot"]["documents"] if d.get("isNested") is True]),
            "sharedClusterOfflineChildDocs": len([d for d in off_s["snapshot"]["documents"] if d.get("isNested") is True]),
            "sharedClusterChildVersionId": live_s_child["versionId"],
            "sharedClusterLiveMatchesOffline": True,
            "sharedClusterNests": len(live_s["snapshot"]["nests"]),
        }

        # ------------------------------------------------------------------
        # 3. save vs save_copy VersionId Basis Separation
        # ------------------------------------------------------------------
        basis_ghz = SCRATCH_DIR / "e2e_save_basis.ghz"
        copy_ghz = SCRATCH_DIR / "e2e_save_copy.ghz"
        for tmp in (basis_ghz, copy_ghz):
            if tmp.exists():
                tmp.unlink()
        shutil.copy2(TOPO_GHZ, basis_ghz)

        ok_open_b, res_open_b = await call_mcp(
            "gh2_document",
            {"action": "open", "path": str(basis_ghz)},
            session=r9_session,
        )
        assert ok_open_b, f"Failed to open {basis_ghz}: {res_open_b}"
        basis_doc_id = res_open_b["docIdentity"]
        basis_epoch = res_open_b["epoch"]
        opened_docs.append(basis_doc_id)

        ok_b0, snap_b0 = await call_mcp(
            "gh2_graphroots_snapshot",
            {"doc_identity": basis_doc_id},
            session=r9_session,
        )
        assert ok_b0 and snap_b0["versionBasis"] == "file_bytes", f"Expected initial file_bytes basis, got {snap_b0}"

        # Find first NumberSlider in opened topology doc and mutate it
        slider_node = next(
            n for n in snap_b0["snapshot"]["nodes"]
            if (n.get("extensions") or {}).get("gh2.sliderConfigJson")
            and json.loads(n["extensions"]["gh2.sliderConfigJson"]).get("kind") == "slider"
        )
        ok_ed_b, res_ed_b = await call_mcp(
            "gh2_edit",
            {
                "doc_identity": basis_doc_id,
                "expected_epoch": basis_epoch,
                "ops": [{"op": "set_slider", "object_id": slider_node["nodeId"], "value": 0.77}],
                "solve": False,
            },
            session=r9_session,
        )
        assert ok_ed_b, f"Mutating slider failed: {res_ed_b}"
        basis_epoch = res_ed_b["epoch"]

        ok_b1, snap_b1 = await call_mcp(
            "gh2_graphroots_snapshot",
            {"doc_identity": basis_doc_id},
            session=r9_session,
        )
        assert ok_b1 and snap_b1["versionBasis"] == "canonical_live_graph", f"Expected canonical_live_graph after edit, got {snap_b1}"

        ok_sc, res_sc = await call_mcp(
            "gh2_document",
            {
                "action": "save_copy",
                "doc_identity": basis_doc_id,
                "expected_epoch": basis_epoch,
                "path": str(copy_ghz),
                "overwrite": True,
            },
            session=r9_session,
        )
        assert ok_sc and res_sc.get("savedCopyVersionId") and res_sc.get("savedCopySha256"), f"save_copy failed: {res_sc}"
        ok_off_cp, off_cp = await call_mcp("gh2_graphroots_snapshot", {"path": str(copy_ghz)})
        assert ok_off_cp and off_cp["versionId"] == res_sc["savedCopyVersionId"]

        ok_b2, snap_b2 = await call_mcp(
            "gh2_graphroots_snapshot",
            {"doc_identity": basis_doc_id},
            session=r9_session,
        )
        assert ok_b2 and snap_b2["versionBasis"] == "canonical_live_graph", f"save_copy must NOT reset live file_bytes basis, got {snap_b2}"

        ok_sv, res_sv = await call_mcp(
            "gh2_document",
            {
                "action": "save",
                "doc_identity": basis_doc_id,
                "expected_epoch": basis_epoch,
                "overwrite": True,
            },
            session=r9_session,
        )
        assert ok_sv, f"save failed: {res_sv}"
        ok_b3, snap_b3 = await call_mcp(
            "gh2_graphroots_snapshot",
            {"doc_identity": basis_doc_id},
            session=r9_session,
        )
        ok_off_b3, off_b3 = await call_mcp("gh2_graphroots_snapshot", {"path": str(basis_ghz)})
        assert ok_b3 and ok_off_b3
        assert snap_b3["versionBasis"] == "file_bytes"
        assert snap_b3["versionId"] == off_b3["versionId"]
        assert snap_b3["versionId"] != snap_b0["versionId"]

        await safe_close_doc(basis_doc_id, session=r9_session)
        opened_docs.remove(basis_doc_id)

        report["checks"]["save_vs_save_copy_basis"] = {
            "initialVersionId": snap_b0["versionId"],
            "mutatedCanonicalVersionId": snap_b1["versionId"],
            "savedCopyVersionId": res_sc["savedCopyVersionId"],
            "afterSaveCopyLiveBasis": snap_b2["versionBasis"],
            "afterSaveLiveVersionId": snap_b3["versionId"],
            "afterSaveLiveBasis": snap_b3["versionBasis"],
        }

        # ------------------------------------------------------------------
        # 4. Live gh2_bake Provenance Lifecycle (stamp, replay, Replace, Undo, Copy, Mutate)
        # ------------------------------------------------------------------
        ok_st, st = await call_mcp("gh2_status", {}, session=r9_session)
        assert ok_st and st.get("gh2BridgeReady") is True
        rhino_serial = st["rhinoDocSerial"]

        slider_io = await find_io_id("Number Slider", "NumberSliderObject", session=r9_session)
        curve_io = "00000000-46a2-4908-8575-16ecfa63d203"

        ok_new, new_doc = await call_mcp(
            "gh2_document",
            {"action": "new", "rhino_doc_serial": rhino_serial},
            session=r9_session,
        )
        assert ok_new, f"gh2_document(new) failed: {new_doc}"
        bake_doc_id = new_doc["docIdentity"]
        bake_epoch = new_doc["epoch"]
        opened_docs.append(bake_doc_id)

        ok_ed1, res_ed1 = await call_mcp(
            "gh2_edit",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "ops": [
                    {"op": "add_object", "io_id": slider_io, "temp_id": "sl", "x": 60, "y": 100},
                    {"op": "set_slider", "object_id": "sl", "value": 0.4},
                    {"op": "add_object", "io_id": curve_io, "temp_id": "crv", "x": 520, "y": 100},
                ],
                "solve": False,
            },
            session=r9_session,
        )
        assert ok_ed1, f"Bake setup edit failed: {res_ed1}"
        bake_epoch = res_ed1["epoch"]
        sl_id = res_ed1["createdObjectIds"]["sl"]
        crv_id = res_ed1["createdObjectIds"]["crv"]

        ok_sc_create, res_sc_create = await call_mcp(
            "gh2_create_script",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "language": "python3",
                "title": "MakeCircle",
                "body": "import Rhino.Geometry as rg\ncrv = rg.ArcCurve(rg.Circle(rg.Point3d(0, 0, 0), 1.0 + float(r) * 10.0))\n",
                "inputs": [{"name": "r", "access": "item", "type_hint": "double"}],
                "outputs": [{"name": "crv", "access": "item", "type_hint": "curve"}],
                "x": 280,
                "y": 100,
                "solve": False,
            },
            session=r9_session,
        )
        assert ok_sc_create, f"gh2_create_script failed: {res_sc_create}"
        bake_epoch = res_sc_create["epoch"]
        sc_id = res_sc_create["objectId"]
        sc_in_pid = res_sc_create["inputs"][0]["paramId"]
        sc_out_pid = next(p["paramId"] for p in res_sc_create["outputs"] if p["name"] == "crv")

        ok_wire, res_wire = await call_mcp(
            "gh2_edit",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "ops": [
                    {"op": "connect", "source_object_id": sl_id, "target_object_id": sc_id, "target_param": sc_in_pid},
                    {"op": "connect", "source_object_id": sc_id, "source_param": sc_out_pid, "target_object_id": crv_id},
                ],
                "solve": True,
            },
            session=r9_session,
        )
        assert ok_wire, f"Bake doc wiring/solve failed: {res_wire}"
        bake_epoch = res_wire["epoch"]

        exec1 = str(uuid.uuid4())
        ok_bk1, bk1 = await call_mcp(
            "gh2_bake",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "rhino_doc_serial": rhino_serial,
                "object_ids": [crv_id],
                "bake_key": "e2e_part",
                "update_mode": "replace",
                "execution_id": exec1,
                "stamp_provenance": True,
            },
            session=r9_session,
        )
        assert ok_bk1 and bk1["executionId"] == exec1, f"Initial bake failed: {bk1}"
        assert bk1["receiptComplete"] is True
        assert bk1["bakedCount"] == 1
        assert bk1["ledgerStatus"] == "recorded"
        assert not bk1.get("stampWarnings"), f"Expected zero stampWarnings, got {bk1.get('stampWarnings')}"
        g1 = bk1["bakedObjects"][0]["rhinoObjectGuid"]
        cleanup_rhino_ids.append(g1)

        pending_exec1 = data_dir / "pending-receipts" / f"{exec1}.json"
        assert not pending_exec1.exists(), f"Pending receipt should be deleted after ack: {pending_exec1}"

        # Read rook.provenance.v1 UserString on g1
        ustring_res = await rhino_exec(
            "import Rhino, System, json\n"
            f"ro = Rhino.RhinoDoc.ActiveDoc.Objects.FindId(System.Guid('{g1}'))\n"
            "raw = ro.Attributes.GetUserString('rook.provenance.v1')\n"
            "print(json.dumps({'count': Rhino.RhinoDoc.ActiveDoc.Objects.Count, 'raw': raw}))\n",
            session=r9_session,
        )
        u_payload = json.loads((ustring_res.get("output") or "").strip().splitlines()[-1])
        raw_stamp = u_payload["raw"]
        count_before_replay = int(u_payload["count"])
        assert raw_stamp and len(raw_stamp.encode("utf-8")) <= 512
        parsed_stamp = json.loads(raw_stamp)
        assert parsed_stamp["v"] == 1 and parsed_stamp["exec"] == exec1 and parsed_stamp["aid"]

        # Duplicate execution_id replay check
        ok_rep1, rep1 = await call_mcp(
            "gh2_bake",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "rhino_doc_serial": rhino_serial,
                "object_ids": [crv_id],
                "bake_key": "e2e_part",
                "update_mode": "replace",
                "execution_id": exec1,
                "stamp_provenance": True,
            },
            session=r9_session,
        )
        assert ok_rep1 and rep1.get("replayed") is True and rep1.get("changed") is False, f"Expected replay, got {rep1}"
        cnt_res = await rhino_exec(
            "import Rhino; print(Rhino.RhinoDoc.ActiveDoc.Objects.Count)\n",
            session=r9_session,
        )
        count_after_replay = int((cnt_res.get("output") or "").strip().splitlines()[-1])
        assert count_after_replay == count_before_replay, "Replay must not create additional Rhino objects"

        # Freshness check on g1
        ok_p1, p1 = await call_mcp(
            "gh2_provenance",
            {"action": "check_staleness", "rhino_object_ids": [g1], "verify_live": True},
            session=r9_session,
        )
        assert ok_p1 and p1["objects"][0]["status"] == "fresh" and p1["objects"][0]["matchSource"] == "userstring_aid", p1
        assert p1["objects"][0]["stampedUserString"] is True, p1

        # Mutate slider -> Replace rebake exec2
        ok_ed2, res_ed2 = await call_mcp(
            "gh2_edit",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "ops": [{"op": "set_slider", "object_id": sl_id, "value": 0.8}],
                "solve": True,
            },
            session=r9_session,
        )
        assert ok_ed2
        bake_epoch = res_ed2["epoch"]

        exec2 = str(uuid.uuid4())
        ok_bk2, bk2 = await call_mcp(
            "gh2_bake",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "rhino_doc_serial": rhino_serial,
                "object_ids": [crv_id],
                "bake_key": "e2e_part",
                "update_mode": "replace",
                "execution_id": exec2,
                "stamp_provenance": True,
            },
            session=r9_session,
        )
        assert ok_bk2 and bk2["bakedCount"] == 1
        g2 = bk2["bakedObjects"][0]["rhinoObjectGuid"]
        cleanup_rhino_ids.append(g2)
        assert g2 != g1

        ok_p2, p2 = await call_mcp(
            "gh2_provenance",
            {"action": "check_staleness", "rhino_object_ids": [g2, g1], "verify_live": True},
            session=r9_session,
        )
        assert ok_p2
        ev2 = {o["rhinoObjectGuid"]: o for o in p2["objects"]}
        assert ev2[g2]["status"] == "fresh", ev2[g2]
        assert ev2[g1]["status"] == "stale", ev2[g1]
        assert ev2[g1]["supersededInLedger"] is True and ev2[g1]["supersededByExecutionId"] == exec2, ev2[g1]
        assert "object_deleted_in_rhino" in ev2[g1]["reasons"] and "superseded_by_rebake" in ev2[g1]["reasons"], ev2[g1]

        # Rhino Undo restoring g1 (and removing g2)
        undo_res = await rhino_exec(
            "import Rhino, System, json\n"
            "doc = Rhino.RhinoDoc.ActiveDoc\n"
            "undone = doc.Undo()\n"
            f"has_g1 = doc.Objects.FindId(System.Guid('{g1}')) is not None\n"
            f"has_g2 = doc.Objects.FindId(System.Guid('{g2}')) is not None\n"
            "print(json.dumps({'undone': undone, 'has_g1': has_g1, 'has_g2': has_g2}))\n",
            session=r9_session,
        )
        undo_info = json.loads((undo_res.get("output") or "").strip().splitlines()[-1])
        assert undo_info["has_g1"] and not undo_info["has_g2"], f"Undo restore check failed: {undo_info}"

        # With slider still at 0.8 -> g1 restored, inputs changed
        ok_pu1, pu1 = await call_mcp(
            "gh2_provenance",
            {"action": "check_staleness", "rhino_object_ids": [g1], "verify_live": True},
            session=r9_session,
        )
        assert ok_pu1
        ev_u1 = pu1["objects"][0]
        assert ev_u1["status"] == "stale" and "gh2_inputs_changed" in ev_u1["reasons"], ev_u1
        assert "object_deleted_in_rhino" not in ev_u1["reasons"], ev_u1
        assert ev_u1["supersededInLedger"] is True, ev_u1

        # Restore slider to 0.4 + solve -> g1 becomes fresh despite historical ledger supersession
        ok_ed3, res_ed3 = await call_mcp(
            "gh2_edit",
            {
                "doc_identity": bake_doc_id,
                "expected_epoch": bake_epoch,
                "ops": [{"op": "set_slider", "object_id": sl_id, "value": 0.4}],
                "solve": True,
            },
            session=r9_session,
        )
        assert ok_ed3
        bake_epoch = res_ed3["epoch"]

        ok_pu2, pu2 = await call_mcp(
            "gh2_provenance",
            {"action": "check_staleness", "rhino_object_ids": [g1], "verify_live": True},
            session=r9_session,
        )
        assert ok_pu2
        ev_u2 = pu2["objects"][0]
        assert ev_u2["status"] == "fresh" and ev_u2["supersededInLedger"] is True, ev_u2

        # Duplicate g1 in Rhino -> userstring_copy fresh, then transform -> output_geometry_modified
        dup_res = await rhino_exec(
            "import Rhino, System, json\n"
            "doc = Rhino.RhinoDoc.ActiveDoc\n"
            f"orig = doc.Objects.FindId(System.Guid('{g1}'))\n"
            "attr = orig.Attributes.Duplicate()\n"
            "gcopy = doc.Objects.Add(orig.Geometry.Duplicate(), attr)\n"
            "print(json.dumps({'copy': str(gcopy)}))\n",
            session=r9_session,
        )
        g_copy = json.loads((dup_res.get("output") or "").strip().splitlines()[-1])["copy"]
        cleanup_rhino_ids.append(g_copy)

        ok_pc1, pc1 = await call_mcp(
            "gh2_provenance",
            {"action": "check_staleness", "rhino_object_ids": [g_copy], "verify_live": True},
            session=r9_session,
        )
        assert ok_pc1
        ev_c1 = pc1["objects"][0]
        assert ev_c1["matchSource"] == "userstring_copy" and ev_c1["status"] == "fresh", ev_c1

        await rhino_exec(
            "import Rhino, System\n"
            "from Rhino.Geometry import Transform, Vector3d\n"
            "doc = Rhino.RhinoDoc.ActiveDoc\n"
            f"doc.Objects.Transform(System.Guid('{g_copy}'), Transform.Translation(Vector3d(20.0, 0.0, 0.0)), True)\n",
            session=r9_session,
        )
        ok_pc2, pc2 = await call_mcp(
            "gh2_provenance",
            {"action": "check_staleness", "rhino_object_ids": [g_copy], "verify_live": True},
            session=r9_session,
        )
        assert ok_pc2
        ev_c2 = pc2["objects"][0]
        assert ev_c2["status"] == "stale" and "output_geometry_modified" in ev_c2["reasons"], ev_c2

        report["checks"]["bake_and_staleness_lifecycle"] = {
            "exec1": exec1,
            "exec2": exec2,
            "g1": g1,
            "g2": g2,
            "gCopy": g_copy,
            "stampUtf8Bytes": len(raw_stamp.encode("utf-8")),
            "replayUnchanged": count_after_replay == count_before_replay,
            "postReplaceG1Reasons": ev2[g1]["reasons"],
            "postUndoMismatchReasons": ev_u1["reasons"],
            "postUndoMatchFresh": ev_u2["status"],
            "copyMatchSource": ev_c1["matchSource"],
            "copyMutatedReasons": ev_c2["reasons"],
        }

        await safe_close_doc(bake_doc_id, session=r9_session)
        opened_docs.remove(bake_doc_id)

        # ------------------------------------------------------------------
        # 5. Sole-Rhino-8 Fallback Verification (verified against real g1)
        # ------------------------------------------------------------------
        synthetic_r8 = r8 or {
            "processId": 999998,
            "port": 19998,
            "rhinoMajorVersion": 8,
            "capabilities": {"v": 1},
            "hostGenerationId": "synthetic-r8",
        }
        with patch.object(targeting, "discover_instances", return_value=[synthetic_r8]):
            ok_fb, fb = await call_mcp(
                "gh2_provenance",
                {
                    "action": "check_staleness",
                    "rhino_object_ids": [g2, g1],
                    "verify_live": True,
                },
            )
        assert ok_fb, f"Sole-Rhino-8 fallback failed: {fb}"
        assert fb["fallbackApplied"] is True and fb["fallbackReason"] == "rhino9_unavailable_only_rhino8", fb
        fb_by_guid = {o["rhinoObjectGuid"]: o for o in fb["objects"]}
        assert fb_by_guid[g2]["status"] == "unknown_source_unloaded", fb_by_guid[g2]
        assert "rhino9_unavailable_only_rhino8" in fb_by_guid[g2]["reasons"], fb_by_guid[g2]
        assert fb_by_guid[g1]["status"] == "unknown_source_unloaded", fb_by_guid[g1]
        assert "rhino9_unavailable_only_rhino8" in fb_by_guid[g1]["reasons"], fb_by_guid[g1]
        assert fb_by_guid[g1]["supersededInLedger"] is True and fb_by_guid[g1]["supersededByExecutionId"] == exec2, fb_by_guid[g1]
        report["checks"]["sole_rhino8_fallback"] = {
            "fallbackApplied": fb["fallbackApplied"],
            "fallbackReason": fb["fallbackReason"],
            "status": fb_by_guid[g2]["status"],
            "reasons": fb_by_guid[g2]["reasons"],
            "g1OfflineSupersededStatus": fb_by_guid[g1]["status"],
        }

        # ------------------------------------------------------------------
        # 6. Zero-Network File Push & readonly Wall (Direct + rook_tools_call)
        # ------------------------------------------------------------------
        push_out_json = SCRATCH_DIR / "e2e_exported_snapshot.json"
        if push_out_json.exists():
            push_out_json.unlink()

        ok_push, res_push = await call_mcp(
            "gh2_graphroots_push",
            {"path": str(TOPO_GHZ), "output_path": str(push_out_json)},
        )
        assert ok_push and res_push["fileResult"]["ok"] is True and res_push["graphqlResult"] is None, res_push
        pushed_snap = json.loads(push_out_json.read_text(encoding="utf-8"))
        validator.ImportSnapshotValidator.validate(pushed_snap)

        os.environ["ROOK_MCP_TOOL_PROFILE"] = "readonly"
        ok_ro_dir, res_ro_dir = await call_mcp(
            "gh2_graphroots_push",
            {"path": str(TOPO_GHZ), "output_path": str(push_out_json)},
        )
        assert not ok_ro_dir and res_ro_dir.get("code") == "tool_profile_blocked", res_ro_dir

        ok_ro_meta, res_ro_meta = await call_mcp(
            "rook_tools_call",
            {
                "name": "gh2_graphroots_push",
                "arguments": {"path": str(TOPO_GHZ), "output_path": str(push_out_json)},
            },
        )
        assert not ok_ro_meta and res_ro_meta.get("code") == "tool_profile_blocked", res_ro_meta

        report["checks"]["push_and_readonly_wall"] = {
            "filePushByteCount": res_push["fileResult"]["byteCount"],
            "directReadonlyError": res_ro_dir.get("code"),
            "metaReadonlyError": res_ro_meta.get("code"),
        }

        # ------------------------------------------------------------------
        # 7. Sidecar-Safe readonly SQLite Verification
        # ------------------------------------------------------------------
        db_path = ledger.provenance_db_path()
        assert db_path.is_file(), f"Provenance SQLite missing at {db_path}"
        with closing(sqlite3.connect(str(db_path))) as conn:
            conn.execute("PRAGMA wal_checkpoint(TRUNCATE);")
            conn.commit()
        wal_path = db_path.with_name(db_path.name + "-wal")
        shm_path = db_path.with_name(db_path.name + "-shm")
        assert not wal_path.exists() and not shm_path.exists(), "Checkpointed SQLite must have zero WAL/SHM before readonly test"

        ok_ro_hist, ro_hist = await call_mcp("gh2_provenance", {"action": "history"})
        assert ok_ro_hist and ro_hist["count"] >= 2, ro_hist
        ok_ro_chk, ro_chk = await call_mcp(
            "gh2_provenance",
            {"action": "check_staleness", "rhino_object_ids": [g1], "verify_live": False},
        )
        assert ok_ro_chk
        assert not wal_path.exists() and not shm_path.exists(), "readonly queries must NEVER create -wal/-shm sidecars"
        report["checks"]["sidecar_free_readonly_sqlite"] = {
            "historyCount": ro_hist["count"],
            "walExistsAfter": wal_path.exists(),
            "shmExistsAfter": shm_path.exists(),
        }

        os.environ["ROOK_MCP_TOOL_PROFILE"] = "full"

        # ------------------------------------------------------------------
        # 8. Optional Live Neo4j / GraphQL Gate
        # ------------------------------------------------------------------
        gql_url = os.environ.get("ROOK_GRAPHROOTS_TEST_URL", "").strip()
        if gql_url:
            ok_gql, res_gql = await call_mcp(
                "gh2_graphroots_push",
                {"path": str(TOPO_GHZ), "push_graphql": True, "graphql_url": gql_url},
            )
            assert ok_gql and res_gql["graphqlResult"]["ok"] is True, res_gql
            report["checks"]["optional_live_neo4j"] = {"skipped": False, "url": gql_url, "ok": True}
        else:
            report["checks"]["optional_live_neo4j"] = {
                "skipped": True,
                "reason": "ROOK_GRAPHROOTS_TEST_URL not set",
            }

        report["ALL_PASSED"] = True
    except Exception as exc:
        report["ALL_PASSED"] = False
        report["error"] = repr(exc)
        report["traceback"] = traceback.format_exc()
        raise
    finally:
        os.environ["ROOK_MCP_TOOL_PROFILE"] = "full"
        for d_id in list(opened_docs):
            await safe_close_doc(d_id, session=r9_session)
        if cleanup_rhino_ids:
            try:
                await rhino_exec(
                    "import Rhino, System\n"
                    "doc = Rhino.RhinoDoc.ActiveDoc\n"
                    f"for g in {json.dumps(cleanup_rhino_ids)}:\n"
                    "    doc.Objects.Delete(System.Guid(g), True)\n",
                    session=r9_session,
                )
            except Exception:
                pass
        (OUT_DIR / "phase-3-e2e-report.json").write_text(
            json.dumps(report, indent=2) + "\n",
            encoding="utf-8",
        )


if __name__ == "__main__":
    asyncio.run(main())
