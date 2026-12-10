"""Tracked test-owned live Rhino 9 E2E verification for Slice 4 (Knowledge, 7-Unit Curriculum & Provenance)."""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import traceback
import uuid
from pathlib import Path
from typing import Any


REPO_ROOT = Path(__file__).resolve().parents[2]
MCP_SRC = REPO_ROOT / "mcp_server" / "src"
READER_PY = REPO_ROOT / "gh2" / "reader-py"
SUPPORT_PY = REPO_ROOT / "gh2" / "support-py"
CURRICULUM_DIR = REPO_ROOT / "knowledge" / "gh2" / "examples" / "curriculum"
DEFAULT_REPORT_PATH = REPO_ROOT / "artifacts" / "rhino9-gh2" / "phase_4" / "slice4-e2e-report.json"
RHINO9_EXE = Path(r"C:\Program Files\Rhino 9\System\Rhino.exe")


def _running_rhino_pids() -> set[int]:
    proc = subprocess.run(
        [
            "powershell",
            "-NoProfile",
            "-Command",
            "Get-Process Rhino -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id",
        ],
        capture_output=True,
        text=True,
    )
    pids: set[int] = set()
    for line in (proc.stdout or "").splitlines():
        token = line.strip()
        if token.isdigit():
            pids.add(int(token))
    return pids


def _parse_tool_result(res: Any) -> tuple[bool, dict[str, Any]]:
    text = res[0].text
    if text.startswith("Error: "):
        return False, json.loads(text[len("Error: ") :])
    return True, json.loads(text)


def _first_scalar(insp: dict[str, Any]) -> float:
    twigs = insp.get("twigs") or []
    assert twigs, f"Expected non-empty twigs in gh2_inspect_output: {insp}"
    items = twigs[0].get("items") or []
    assert items, f"Expected non-empty items in twig 0: {insp}"
    item0 = items[0]
    val = item0.get("value", item0) if isinstance(item0, dict) else item0
    if isinstance(val, dict) and "text" in val:
        return float(str(val["text"]).strip())
    return float(val)


def _extract_metadata_map(insp: dict[str, Any]) -> dict[str, Any]:
    """Extract key/value MetaData pairs from gh2_inspect_output commonMeta/twigMeta/itemMeta."""
    found: dict[str, Any] = {}

    def _consume_entries(entries: Any) -> None:
        if isinstance(entries, dict):
            for k, v in entries.items():
                found[str(k)] = v
        elif isinstance(entries, list):
            for entry in entries:
                if isinstance(entry, dict) and "key" in entry:
                    found[str(entry["key"])] = entry.get("value")

    _consume_entries(insp.get("commonMeta"))
    for twig in insp.get("twigs") or []:
        _consume_entries(twig.get("twigMeta"))
        for im in twig.get("itemMeta") or []:
            if isinstance(im, dict):
                _consume_entries(im.get("meta"))
    return found


def _archive_projection(snap: dict[str, Any]) -> dict[str, Any]:
    """Canonical GraphRoots interchange projection matching verify_phase_3_e2e parity contract."""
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
        f"{e['sourcePortId']}->{e['targetPortId']}": (e.get("extensions") or {}).get("gh2.wireOrder")
        for e in snap["edges"]
    }
    groups = sorted((gm["groupNodeId"], gm["memberNodeId"]) for gm in snap["groupMemberships"])
    nests = sorted(
        (ne["parentDocumentId"], ne["parentVersionId"], ne["childDocumentId"], ne["childVersionId"])
        for ne in snap["nests"]
    )
    return {
        "documentId": root_doc["documentId"],
        "versionId": root_doc["versionId"],
        "versionBasis": (root_doc.get("extensions") or {}).get("gh2.versionBasis"),
        "fileSha256": (root_doc.get("extensions") or {}).get("gh2.fileSha256"),
        "nodes": nodes,
        "ports": ports,
        "edges": edges,
        "groups": groups,
        "nests": nests,
    }


def _sidecars_for(db_path: Path) -> list[str]:
    return [p.name for p in db_path.parent.glob(f"{db_path.name}-*") if p.is_file()]


async def _wait_for_spawned_rhino9_session(
    server: Any,
    *,
    spawned_pid: int,
    proc: subprocess.Popen[Any],
    timeout_seconds: float = 120.0,
) -> tuple[str, str]:
    deadline = time.monotonic() + timeout_seconds
    gh2_poke_sent = False
    last_state: Any = None
    session_name = f"rhino-{spawned_pid}"

    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"Spawned Rhino 9 PID {spawned_pid} exited early with code {proc.returncode}")

        ok_s, sess_data = _parse_tool_result(await server.call_tool("rhino_sessions", {}))
        last_state = sess_data
        if ok_s:
            for item in sess_data.get("sessions") or []:
                pid = item.get("processId")
                sname = item.get("session") or item.get("sessionId")
                if pid == spawned_pid or sname == session_name:
                    session_name = str(sname or session_name)
                    liveness = item.get("liveness") or {}
                    if liveness.get("state") != "live":
                        continue

                    ok_st, st = _parse_tool_result(
                        await server.call_tool("gh2_status", {"session": session_name})
                    )
                    last_state = {"session": item, "gh2_status": (ok_st, st)}
                    if ok_st and st.get("gh2BridgeReady"):
                        host_gen = str(st.get("hostGenerationId") or item.get("hostGenerationId") or "")
                        return session_name, host_gen

                    if not gh2_poke_sent:
                        try:
                            await server.call_tool(
                                "rhino_execute",
                                {
                                    "session": session_name,
                                    "code": "import Rhino\nRhino.RhinoApp.RunScript('_-Grasshopper2 _Enter', False)\n",
                                },
                            )
                        except Exception:
                            pass
                        gh2_poke_sent = True

        await asyncio.sleep(1.0)

    raise TimeoutError(f"Timed out waiting {timeout_seconds}s for spawned Rhino 9 PID {spawned_pid}: {last_state}")


async def run_e2e(*, report_path: Path) -> dict[str, Any]:
    preexisting_pids = _running_rhino_pids()
    scratch_data_dir = Path(tempfile.mkdtemp(prefix="rook-gh2-slice4-e2e-"))
    scratch_work_dir = Path(tempfile.mkdtemp(prefix="rook-gh2-slice4-work-"))

    # Isolate data dir and enable full toolset BEFORE importing Rook modules.
    os.environ["ROOK_GH2_DATA_DIR"] = str(scratch_data_dir)
    os.environ["ROOK_MCP_TOOL_PROFILE"] = "full"

    for p in (str(MCP_SRC), str(READER_PY), str(SUPPORT_PY)):
        if p not in sys.path:
            sys.path.insert(0, p)

    from rook import server  # noqa: PLC0415
    from rook.gh2_index.contracts import load_contracts  # noqa: PLC0415
    import rook_gh2_reader as py_reader  # noqa: PLC0415

    table, limits, *_ = load_contracts()

    report: dict[str, Any] = {
        "preexistingRhinoPids": sorted(preexisting_pids),
        "spawnedRhinoPid": None,
        "spawnedSession": None,
        "hostGenerationId": None,
        "scratchDataDir": str(scratch_data_dir),
        "checks": {},
        "ALL_PASSED": False,
    }

    proc: subprocess.Popen[Any] | None = None
    spawned_session: str | None = None
    host_gen: str | None = None
    opened_docs: list[str] = []
    cleanup_rhino_ids: list[str] = []

    async def call_mcp(name: str, args: dict[str, Any] | None = None) -> tuple[bool, dict[str, Any]]:
        res = await server.call_tool(name, dict(args or {}))
        return _parse_tool_result(res)

    async def _verify_spawned_ownership() -> bool:
        if proc is None or proc.poll() is not None or not spawned_session or not host_gen:
            return False
        try:
            ok_chk, st_chk = await call_mcp("gh2_status", {"session": spawned_session})
            return bool(ok_chk and str(st_chk.get("hostGenerationId") or "") == host_gen)
        except Exception:
            return False

    async def safe_close_doc(doc_id: str) -> bool:
        if not await _verify_spawned_ownership():
            return False
        try:
            ok, snap = await call_mcp("gh2_snapshot", {"doc_identity": doc_id, "session": spawned_session})
            if not ok:
                return False
            ok_close, _ = await call_mcp(
                "gh2_document",
                {
                    "action": "close",
                    "session": spawned_session,
                    "doc_identity": doc_id,
                    "expected_epoch": snap["epoch"],
                    "discard_unsaved": True,
                },
            )
            return bool(ok_close)
        except Exception:
            return False

    async def verify_and_solve(path: Path) -> tuple[str, int]:
        ok_open, opened = await call_mcp("gh2_document", {"action": "open", "path": str(path), "session": spawned_session})
        assert ok_open, f"Open failed for {path.name}: {opened}"
        doc_id = str(opened["docIdentity"])
        opened_docs.append(doc_id)
        ep = int(opened["epoch"])
        ok_solve, solved = await call_mcp(
            "gh2_edit",
            {"doc_identity": doc_id, "expected_epoch": ep, "ops": [], "solve": True, "session": spawned_session},
        )
        assert ok_solve, f"Solve failed for {path.name}: {solved}"
        return doc_id, int(solved["epoch"])

    try:
        # 1. Offline query fallback (zero DB written) + offline gh2_knowledge_index (zero Rhino required)
        ok_q0, q0 = await call_mcp("gh2_knowledge_query", {"query": "slider bounds", "tier": "context"})
        assert ok_q0 and q0.get("indexStatus") == "unbuilt" and len(q0.get("items") or []) >= 1, q0
        assert q0["items"][0].get("sourceKind") == "curated_note", q0["items"][0]

        ok_idx0, idx0 = await call_mcp("gh2_knowledge_index", {"include_live_library": False})
        assert ok_idx0, f"Offline gh2_knowledge_index failed: {idx0}"
        counts0 = idx0.get("countsBySource") or {}
        assert int(counts0.get("curated_note", 0)) >= 27, idx0
        db_path = scratch_data_dir / "gh2-knowledge.sqlite3"
        assert db_path.is_file(), f"Missing indexed DB at {db_path}"
        assert _sidecars_for(db_path) == [], f"Unexpected WAL/SHM sidecars: {_sidecars_for(db_path)}"

        ok_q0b, q0b = await call_mcp("gh2_knowledge_query", {"query": "slider bounds", "tier": "context"})
        assert ok_q0b and q0b.get("indexStatus") == "indexed" and len(q0b.get("items") or []) >= 1, q0b
        report["checks"]["offlineKnowledgeBootstrap"] = {
            "ok": True,
            "fallbackHits": q0.get("totalHits"),
            "indexedHits": q0b.get("totalHits"),
            "offlineCountsBySource": counts0,
            "sidecars": [],
        }

        # 2. Spawn test-owned Rhino 9 instance
        if not RHINO9_EXE.is_file():
            raise FileNotFoundError(f"Rhino 9 executable not found: {RHINO9_EXE}")
        proc = subprocess.Popen([str(RHINO9_EXE), "/nosplash"])
        report["spawnedRhinoPid"] = proc.pid

        spawned_session, host_gen = await _wait_for_spawned_rhino9_session(
            server,
            spawned_pid=proc.pid,
            proc=proc,
            timeout_seconds=120.0,
        )
        report["spawnedSession"] = spawned_session
        report["hostGenerationId"] = host_gen

        ok_st, st = await call_mcp("gh2_status", {"session": spawned_session})
        assert ok_st and st.get("gh2BridgeReady"), f"gh2_status not ready: {st}"
        rhino_serial = st["rhinoDocSerial"]

        # 3. Live knowledge indexing + gh2_record_learning + immediate query hit
        ok_idx, idx = await call_mcp(
            "gh2_knowledge_index",
            {"include_live_library": True, "session": spawned_session},
        )
        assert ok_idx, f"gh2_knowledge_index failed: {idx}"
        counts = idx.get("countsBySource") or {}
        assert int(counts.get("curated_note", 0)) >= 27, idx
        assert int(counts.get("live_library", 0)) > 0, idx
        assert idx.get("liveLibraryStatus") == "indexed", idx
        assert _sidecars_for(db_path) == [], f"Unexpected WAL/SHM sidecars: {_sidecars_for(db_path)}"

        probe_token = f"rook_slice4_live_e2e_token_{uuid.uuid4().hex[:8]}"
        ok_rec, rec = await call_mcp(
            "gh2_record_learning",
            {
                "note_id": "slice4_e2e_probe_note",
                "note_type": "struggle",
                "title": f"Slice 4 Live E2E Probe ({probe_token})",
                "summary": f"Verified user note lookup token {probe_token} on live Rhino 9 session.",
                "tags": ["e2e", "slice4"],
            },
        )
        assert ok_rec, f"gh2_record_learning failed: {rec}"

        ok_q1, q1 = await call_mcp("gh2_knowledge_query", {"query": probe_token, "tier": "context"})
        assert ok_q1 and len(q1.get("items") or []) >= 1, q1
        assert q1["items"][0].get("sourceKind") == "user_note", q1["items"][0]
        report["checks"]["liveIndexAndRecordLearning"] = {
            "ok": True,
            "countsBySource": counts,
            "recordedTopSourceKind": q1["items"][0].get("sourceKind"),
        }

        # 4. Unit 1: Basics & Editing (resolve length -> mutate slider -> inspect -> gh2_undo -> restored)
        u1_path = CURRICULUM_DIR / "unit-01-basics-and-editing.ghz"
        doc1, ep1 = await verify_and_solve(u1_path)
        ok_e1, e1 = await call_mcp("gh2_errors", {"doc_identity": doc1, "session": spawned_session})
        assert ok_e1 and len(e1.get("errors") or []) == 0, e1
        ok_sn1, sn1 = await call_mcp("gh2_snapshot", {"doc_identity": doc1, "session": spawned_session})
        assert ok_sn1
        sl1_obj = next(o for o in sn1["objects"] if "NumberSliderObject" in (o.get("typeName") or ""))
        out1_obj = next(o for o in sn1["objects"] if "NumberParameter" in (o.get("typeName") or ""))

        ok_out1a, out1a = await call_mcp("gh2_inspect_output", {"doc_identity": doc1, "object_id": out1_obj["instanceId"], "session": spawned_session})
        assert ok_out1a
        u1_init = _first_scalar(out1a)
        assert abs(u1_init - 3.14159265) < 0.02, u1_init

        ok_m1, m1 = await call_mcp(
            "gh2_edit",
            {"doc_identity": doc1, "expected_epoch": ep1, "ops": [{"op": "set_slider", "object_id": sl1_obj["instanceId"], "value": 0.8}], "solve": True, "session": spawned_session},
        )
        assert ok_m1, m1
        ep1 = int(m1["epoch"])
        ok_out1b, out1b = await call_mcp("gh2_inspect_output", {"doc_identity": doc1, "object_id": out1_obj["instanceId"], "session": spawned_session})
        assert ok_out1b
        u1_mut = _first_scalar(out1b)
        assert abs(u1_mut - 5.0265482) < 0.02, u1_mut

        ok_und1, und1 = await call_mcp(
            "gh2_undo",
            {"doc_identity": doc1, "expected_epoch": ep1, "steps": 1, "solve": True, "session": spawned_session},
        )
        assert ok_und1, und1
        ok_out1c, out1c = await call_mcp("gh2_inspect_output", {"doc_identity": doc1, "object_id": out1_obj["instanceId"], "session": spawned_session})
        assert ok_out1c
        u1_rest = _first_scalar(out1c)
        assert abs(u1_rest - u1_init) < 1e-4, u1_rest
        assert await safe_close_doc(doc1), f"Failed to close Unit 1 doc {doc1}"
        opened_docs.remove(doc1)
        report["checks"]["unit01"] = {"ok": True, "initial": u1_init, "mutated": u1_mut, "restored": u1_rest}

        # 5. Unit 2: Data Trees & Modifiers (live twigs + offline modifiers parity)
        u2_path = CURRICULUM_DIR / "unit-02-datatrees-and-modifiers.ghz"
        doc2, _ = await verify_and_solve(u2_path)
        ok_e2, e2 = await call_mcp("gh2_errors", {"doc_identity": doc2, "session": spawned_session})
        assert ok_e2 and len(e2.get("errors") or []) == 0, e2
        ok_sn2, sn2 = await call_mcp("gh2_snapshot", {"doc_identity": doc2, "session": spawned_session})
        assert ok_sn2
        graft_obj = next(o for o in sn2["objects"] if (o.get("modifiers") or {}).get("graft") is True)
        flat_obj = next(o for o in sn2["objects"] if (o.get("modifiers") or {}).get("flatten") is True)
        ok_ig, ig = await call_mcp("gh2_inspect_output", {"doc_identity": doc2, "object_id": graft_obj["instanceId"], "session": spawned_session})
        ok_if, ifl = await call_mcp("gh2_inspect_output", {"doc_identity": doc2, "object_id": flat_obj["instanceId"], "session": spawned_session})
        assert ok_ig and ok_if
        graft_paths = [t["path"] for t in ig["twigs"]]
        flat_paths = [t["path"] for t in ifl["twigs"]]
        assert graft_paths == ["{0}", "{1}", "{2}"], graft_paths
        assert all(len(t.get("items") or []) == 1 for t in ig["twigs"]), ig
        assert flat_paths == ["{0}"] and len(ifl["twigs"][0].get("items") or []) == 3, ifl
        assert await safe_close_doc(doc2), f"Failed to close Unit 2 doc {doc2}"
        opened_docs.remove(doc2)

        topo2 = json.loads(py_reader.extract_topology(u2_path, table, limits).decode("utf-8"))
        mods2 = {
            k
            for d_o in topo2["documents"]
            for o in d_o["objects"]
            for p in o.get("ports") or []
            for k, v in (p.get("modifiers") or {}).items()
            if v is True and k not in ("expression_text", "expression_enabled")
        }
        assert {"graft", "simplify", "flatten"} <= mods2, mods2
        report["checks"]["unit02"] = {"ok": True, "graftPaths": graft_paths, "flatPaths": flat_paths, "offlineModifiers": sorted(mods2)}

        # 6. Unit 3: MetaData Pipelines (exact structured key/value verification)
        u3_path = CURRICULUM_DIR / "unit-03-metadata-pipelines.ghz"
        doc3, _ = await verify_and_solve(u3_path)
        ok_e3, e3 = await call_mcp("gh2_errors", {"doc_identity": doc3, "session": spawned_session})
        assert ok_e3 and len(e3.get("errors") or []) == 0, e3
        ok_sn3, sn3 = await call_mcp("gh2_snapshot", {"doc_identity": doc3, "session": spawned_session})
        assert ok_sn3
        ac3_obj = next(
            o
            for o in sn3["objects"]
            if o.get("ioId") == "00000000-7e68-47b3-96a3-8507175f8182" or "Assign" in (o.get("typeName") or "")
        )
        ok_out3, out3 = await call_mcp(
            "gh2_inspect_output",
            {"doc_identity": doc3, "object_id": ac3_obj["instanceId"], "include_metadata": True, "session": spawned_session},
        )
        assert ok_out3
        md3 = _extract_metadata_map(out3)
        assert md3.get("rook_unit") == "unit-03" and md3.get("material_tag") == "anodized_aluminum", {"extracted": md3, "raw": out3}
        assert await safe_close_doc(doc3), f"Failed to close Unit 3 doc {doc3}"
        opened_docs.remove(doc3)
        report["checks"]["unit03"] = {"ok": True, "metaData": {"rook_unit": md3["rook_unit"], "material_tag": md3["material_tag"]}}

        # 7. Unit 4: Blank .3dm fallback (0 errors + 0.6) -> bind Rhino 9 line len 12.0 -> 12.0
        u4_path = CURRICULUM_DIR / "unit-04-rhino-referencing.ghz"
        doc4, ep4 = await verify_and_solve(u4_path)
        ok_e4, e4 = await call_mcp("gh2_errors", {"doc_identity": doc4, "session": spawned_session})
        assert ok_e4 and len(e4.get("errors") or []) == 0, f"Unit 4 failed in blank .3dm: {e4}"
        ok_sn4, sn4 = await call_mcp("gh2_snapshot", {"doc_identity": doc4, "session": spawned_session})
        assert ok_sn4
        fb_obj = next(o for o in sn4["objects"] if "NumberParameter" in (o.get("typeName") or ""))
        ref_crv_obj = next(o for o in sn4["objects"] if "CurveParameter" in (o.get("typeName") or ""))
        ref_len_obj = next(o for o in sn4["objects"] if "MeasureLength" in (o.get("typeName") or ""))

        ok_fb, out_fb = await call_mcp("gh2_inspect_output", {"doc_identity": doc4, "object_id": fb_obj["instanceId"], "session": spawned_session})
        assert ok_fb
        fb_val = _first_scalar(out_fb)
        assert abs(fb_val - 0.6) < 1e-4, fb_val

        ref_exec = await call_mcp(
            "rhino_execute",
            {
                "session": spawned_session,
                "code": (
                    "import Rhino\n"
                    "from Rhino.Geometry import Point3d, LineCurve\n"
                    "g = Rhino.RhinoDoc.ActiveDoc.Objects.AddCurve(LineCurve(Point3d(0,0,0), Point3d(12,0,0)))\n"
                    "print(str(g))\n"
                ),
            },
        )
        assert ref_exec[0]
        ref_guid = (ref_exec[1].get("output") or "").strip().splitlines()[-1].strip()
        cleanup_rhino_ids.append(ref_guid)

        ok_rf, rf = await call_mcp(
            "gh2_reference",
            {
                "session": spawned_session,
                "doc_identity": doc4,
                "expected_epoch": ep4,
                "action": "set",
                "object_id": ref_crv_obj["instanceId"],
                "rhino_doc_serial": rhino_serial,
                "rhino_object_ids": [ref_guid],
                "solve": True,
            },
        )
        assert ok_rf and rf.get("referencedCount") == 1, rf
        ok_rl, out_rl = await call_mcp("gh2_inspect_output", {"doc_identity": doc4, "object_id": ref_len_obj["instanceId"], "session": spawned_session})
        assert ok_rl
        ref_len = _first_scalar(out_rl)
        assert abs(ref_len - 12.0) < 1e-4, ref_len
        assert await safe_close_doc(doc4), f"Failed to close Unit 4 doc {doc4}"
        opened_docs.remove(doc4)
        report["checks"]["unit04"] = {"ok": True, "blank3dmErrors": 0, "fallbackVal": fb_val, "referencedLen": ref_len}

        # 8. Unit 5: C# & Python 3 Scripting with strict ordered wire preservation
        u5_path = CURRICULUM_DIR / "unit-05-scripting-csharp-py3.ghz"
        doc5, ep5 = await verify_and_solve(u5_path)
        ok_e5, e5 = await call_mcp("gh2_errors", {"doc_identity": doc5, "session": spawned_session})
        assert ok_e5 and len(e5.get("errors") or []) == 0, e5
        ok_sn5_pre, sn5_pre = await call_mcp(
            "gh2_snapshot",
            {"doc_identity": doc5, "include_layout": True, "session": spawned_session},
        )
        assert ok_sn5_pre
        wires5_pre = [(str(w["sourceParamId"]), str(w["targetParamId"])) for w in (sn5_pre.get("wires") or [])]
        cs5_obj = next(o for o in sn5_pre["objects"] if "CSharp" in (o.get("typeName") or ""))
        py5_obj = next(o for o in sn5_pre["objects"] if "Python" in (o.get("typeName") or ""))
        out5_obj = max(
            (o for o in sn5_pre["objects"] if "NumberParameter" in (o.get("typeName") or "")),
            key=lambda o: float((o.get("pivot") or {}).get("x", 0.0)),
        )
        ok_out5a, out5a = await call_mcp("gh2_inspect_output", {"doc_identity": doc5, "object_id": out5_obj["instanceId"], "session": spawned_session})
        assert ok_out5a
        u5_before = _first_scalar(out5a)
        assert abs(u5_before - 15.5) < 1e-4, u5_before

        ok_ucs, ucs = await call_mcp(
            "gh2_update_script",
            {"session": spawned_session, "doc_identity": doc5, "expected_epoch": ep5, "object_id": cs5_obj["instanceId"], "body": "y = x * 2.0;", "solve": True},
        )
        assert ok_ucs, ucs
        ep5 = int(ucs["epoch"])
        ok_upy, upy = await call_mcp(
            "gh2_update_script",
            {"session": spawned_session, "doc_identity": doc5, "expected_epoch": ep5, "object_id": py5_obj["instanceId"], "body": "y = float(x) + 10.0\n", "solve": True},
        )
        assert ok_upy, upy
        ok_e5p, e5p = await call_mcp("gh2_errors", {"doc_identity": doc5, "session": spawned_session})
        assert ok_e5p and len(e5p.get("errors") or []) == 0, e5p
        ok_sn5_post, sn5_post = await call_mcp("gh2_snapshot", {"doc_identity": doc5, "session": spawned_session})
        wires5_post = [(str(w["sourceParamId"]), str(w["targetParamId"])) for w in (sn5_post.get("wires") or [])]
        assert wires5_post == wires5_pre and len(wires5_pre) == 3, {"pre": wires5_pre, "post": wires5_post}
        ok_out5b, out5b = await call_mcp("gh2_inspect_output", {"doc_identity": doc5, "object_id": out5_obj["instanceId"], "session": spawned_session})
        u5_after = _first_scalar(out5b)
        assert abs(u5_after - 17.0) < 1e-4, u5_after
        assert await safe_close_doc(doc5), f"Failed to close Unit 5 doc {doc5}"
        opened_docs.remove(doc5)
        report["checks"]["unit05"] = {"ok": True, "before": u5_before, "after": u5_after, "orderedWires": len(wires5_pre)}

        # 9. Unit 6: Clusters, Boundary Pins & Groups (live pins/wires + 2 offline topology docs)
        u6_path = CURRICULUM_DIR / "unit-06-clusters-and-groups.ghz"
        doc6, _ = await verify_and_solve(u6_path)
        ok_e6, e6 = await call_mcp("gh2_errors", {"doc_identity": doc6, "session": spawned_session})
        assert ok_e6 and len(e6.get("errors") or []) == 0, e6
        ok_sn6, sn6 = await call_mcp(
            "gh2_snapshot",
            {"doc_identity": doc6, "include_layout": True, "session": spawned_session},
        )
        assert ok_sn6
        cluster_obj = next(o for o in sn6["objects"] if o.get("innerDocIdentity"))
        in_pins_meta = [
            {
                "id": str(p.get("instanceId") or p.get("paramId")),
                "name": str(p.get("userName") or p.get("name") or "").strip(),
            }
            for p in (cluster_obj.get("inputs") or [])
        ]
        out_pins_meta = [
            {
                "id": str(p.get("instanceId") or p.get("paramId")),
                "name": str(p.get("userName") or p.get("name") or "").strip(),
            }
            for p in (cluster_obj.get("outputs") or [])
        ]
        in_pins = [m["id"] for m in in_pins_meta]
        out_pins = [m["id"] for m in out_pins_meta]
        assert len(in_pins) >= 2 and all(m["name"] for m in in_pins_meta), in_pins_meta
        assert len(out_pins) >= 1 and all(m["name"] for m in out_pins_meta), out_pins_meta
        root_wires = {(str(w["sourceParamId"]), str(w["targetParamId"])) for w in (sn6.get("wires") or [])}
        num_objs6 = sorted(
            (o for o in sn6["objects"] if "NumberParameter" in (o.get("typeName") or "")),
            key=lambda o: (float((o.get("pivot") or {}).get("x", 0.0)), float((o.get("pivot") or {}).get("y", 0.0))),
        )
        assert len(num_objs6) == 3, num_objs6
        out6_obj = num_objs6[2]
        expected_root_wires = {
            (num_objs6[0]["instanceId"], in_pins[0]),
            (num_objs6[1]["instanceId"], in_pins[1]),
            (out_pins[0], out6_obj["instanceId"]),
        }
        assert root_wires == expected_root_wires, {"expected": expected_root_wires, "actual": root_wires}
        ok_out6, out6 = await call_mcp("gh2_inspect_output", {"doc_identity": doc6, "object_id": out6_obj["instanceId"], "session": spawned_session})
        u6_val = _first_scalar(out6)
        assert abs(u6_val - 13.0) < 1e-4, u6_val
        assert await safe_close_doc(doc6), f"Failed to close Unit 6 doc {doc6}"
        opened_docs.remove(doc6)

        topo6 = json.loads(py_reader.extract_topology(u6_path, table, limits).decode("utf-8"))
        assert len(topo6.get("documents") or []) >= 2, topo6
        off_root_wires = {(str(w["source_port_id"]), str(w["target_port_id"])) for w in (topo6["documents"][0].get("wires") or [])}
        assert off_root_wires == root_wires, {"live": root_wires, "offline": off_root_wires}

        inner_doc = topo6["documents"][1]
        inner_objs = inner_doc.get("objects") or []
        inner_mul = next(o for o in inner_objs if o.get("nick_name") == "InnerMul")
        inner_add = next(o for o in inner_objs if o.get("nick_name") == "InnerAdd")
        mul_a = next(str(p["port_id"]) for p in inner_mul["ports"] if p["name"] == "a" and p["direction"] == "In")
        mul_y = next(str(p["port_id"]) for p in inner_mul["ports"] if p["name"] == "y" and p["direction"] == "Out")
        add_x = next(str(p["port_id"]) for p in inner_add["ports"] if p["name"] == "x" and p["direction"] == "In")
        add_b = next(str(p["port_id"]) for p in inner_add["ports"] if p["name"] == "b" and p["direction"] == "In")
        add_z = next(str(p["port_id"]) for p in inner_add["ports"] if p["name"] == "z" and p["direction"] == "Out")
        listen_ports = [
            str(p["port_id"])
            for o in inner_objs
            if "Listen" in (o.get("type_name") or "")
            for p in (o.get("ports") or [])
            if p["direction"] == "Out"
        ]
        shout_port = next(
            str(p["port_id"])
            for o in inner_objs
            if "Shout" in (o.get("type_name") or "")
            for p in (o.get("ports") or [])
            if p["direction"] == "In"
        )
        assert len(listen_ports) == 2
        inner_wires = {(str(w["source_port_id"]), str(w["target_port_id"])) for w in (inner_doc.get("wires") or [])}
        expected_inner_wires = {
            (listen_ports[0], mul_a),
            (mul_y, add_x),
            (listen_ports[1], add_b),
            (add_z, shout_port),
        }
        assert inner_wires == expected_inner_wires, {"expected": expected_inner_wires, "actual": inner_wires}

        # Verify gh2_cluster creation receipt inputParams/outputParams match reopened snapshot pins verbatim
        num_io = str(num_objs6[0]["ioId"])
        ok_d6r, d6r = await call_mcp("gh2_document", {"action": "new", "rhino_doc_serial": rhino_serial, "session": spawned_session})
        assert ok_d6r, d6r
        doc6_tmp, ep6_tmp = str(d6r["docIdentity"]), int(d6r["epoch"])
        opened_docs.append(doc6_tmp)
        ok_sa, sa = await call_mcp(
            "gh2_create_script",
            {
                "session": spawned_session,
                "doc_identity": doc6_tmp,
                "expected_epoch": ep6_tmp,
                "language": "python3",
                "title": "ReceiptMul",
                "body": "y = float(a) * 2.0\n",
                "inputs": [{"name": "a", "access": "item", "type_hint": "double"}],
                "outputs": [{"name": "y", "access": "item", "type_hint": "double"}],
                "x": 240,
                "y": 100,
                "solve": False,
            },
        )
        assert ok_sa, sa
        ep6_tmp = int(sa["epoch"])
        sa_id = str(sa["objectId"])
        sa_in = next(str(p["paramId"]) for p in sa["inputs"] if p["name"] == "a")
        sa_out = next(str(p["paramId"]) for p in sa["outputs"] if p["name"] == "y")
        ok_sb, sb = await call_mcp(
            "gh2_create_script",
            {
                "session": spawned_session,
                "doc_identity": doc6_tmp,
                "expected_epoch": ep6_tmp,
                "language": "python3",
                "title": "ReceiptAdd",
                "body": "z = float(x) + float(b)\n",
                "inputs": [{"name": "x", "access": "item", "type_hint": "double"}, {"name": "b", "access": "item", "type_hint": "double"}],
                "outputs": [{"name": "z", "access": "item", "type_hint": "double"}],
                "x": 420,
                "y": 120,
                "solve": False,
            },
        )
        assert ok_sb, sb
        ep6_tmp = int(sb["epoch"])
        sb_id = str(sb["objectId"])
        sb_inx = next(str(p["paramId"]) for p in sb["inputs"] if p["name"] == "x")
        sb_inb = next(str(p["paramId"]) for p in sb["inputs"] if p["name"] == "b")
        sb_out = next(str(p["paramId"]) for p in sb["outputs"] if p["name"] == "z")
        ok_w6r, w6r = await call_mcp(
            "gh2_edit",
            {
                "session": spawned_session,
                "doc_identity": doc6_tmp,
                "expected_epoch": ep6_tmp,
                "ops": [
                    {"op": "add_object", "io_id": num_io, "temp_id": "in_a", "x": 60, "y": 80},
                    {"op": "add_object", "io_id": num_io, "temp_id": "in_b", "x": 60, "y": 180},
                    {"op": "set_persistent_data", "object_id": "in_a", "values": [4.0]},
                    {"op": "set_persistent_data", "object_id": "in_b", "values": [5.0]},
                    {"op": "add_object", "io_id": num_io, "temp_id": "out_c", "x": 640, "y": 120},
                    {"op": "connect", "source_object_id": "in_a", "target_object_id": sa_id, "target_param": sa_in},
                    {"op": "connect", "source_object_id": sa_id, "source_param": sa_out, "target_object_id": sb_id, "target_param": sb_inx},
                    {"op": "connect", "source_object_id": "in_b", "target_object_id": sb_id, "target_param": sb_inb},
                    {"op": "connect", "source_object_id": sb_id, "source_param": sb_out, "target_object_id": "out_c"},
                ],
                "solve": True,
            },
        )
        assert ok_w6r, w6r
        ep6_tmp = int(w6r["epoch"])
        ok_cl_create, cl_create = await call_mcp(
            "gh2_cluster",
            {"session": spawned_session, "doc_identity": doc6_tmp, "expected_epoch": ep6_tmp, "action": "create", "object_ids": [sa_id, sb_id], "name": "Unit06ReceiptCheck"},
        )
        assert ok_cl_create and cl_create.get("clusterId"), cl_create
        receipt_in_pins = [
            (str(p.get("paramId") or ""), str(p.get("name") or "").strip())
            for p in (cl_create.get("inputParams") or [])
        ]
        receipt_out_pins = [
            (str(p.get("paramId") or ""), str(p.get("name") or "").strip())
            for p in (cl_create.get("outputParams") or [])
        ]
        assert len(receipt_in_pins) >= 2 and all(pid and pname for pid, pname in receipt_in_pins), cl_create
        assert len(receipt_out_pins) >= 1 and all(pid and pname for pid, pname in receipt_out_pins), cl_create
        u6_receipt_path = scratch_work_dir / "unit06_receipt_check.ghz"
        ok_sv6r, _ = await call_mcp(
            "gh2_document",
            {"session": spawned_session, "action": "save", "doc_identity": doc6_tmp, "expected_epoch": int(cl_create["epoch"]), "path": str(u6_receipt_path), "overwrite": True},
        )
        assert ok_sv6r
        assert await safe_close_doc(doc6_tmp), f"Failed to close temp cluster doc {doc6_tmp}"
        opened_docs.remove(doc6_tmp)

        doc6_re, _ = await verify_and_solve(u6_receipt_path)
        ok_sn6r, sn6r = await call_mcp("gh2_snapshot", {"doc_identity": doc6_re, "session": spawned_session})
        assert ok_sn6r
        cl6r_obj = next(o for o in sn6r["objects"] if o.get("innerDocIdentity"))
        snap_in_pins = [
            (str(p.get("instanceId") or p.get("paramId") or ""), str(p.get("userName") or p.get("name") or "").strip())
            for p in (cl6r_obj.get("inputs") or [])
        ]
        snap_out_pins = [
            (str(p.get("instanceId") or p.get("paramId") or ""), str(p.get("userName") or p.get("name") or "").strip())
            for p in (cl6r_obj.get("outputs") or [])
        ]
        assert receipt_in_pins == snap_in_pins, {"receipt": receipt_in_pins, "snapshot": snap_in_pins}
        assert receipt_out_pins == snap_out_pins, {"receipt": receipt_out_pins, "snapshot": snap_out_pins}
        assert await safe_close_doc(doc6_re), f"Failed to close reopened cluster doc {doc6_re}"
        opened_docs.remove(doc6_re)

        report["checks"]["unit06"] = {
            "ok": True,
            "inputPins": in_pins_meta,
            "outputPins": out_pins_meta,
            "outputVal": u6_val,
            "offlineDocs": len(topo6["documents"]),
            "externalWireCount": len(root_wires),
            "internalWireCount": len(inner_wires),
            "createReceiptMatchesReopen": True,
        }

        # 10. Unit 7: Double Replace bake -> strict deletedRhinoGuids -> stale/fresh -> canonical GraphRoots parity -> push
        u7_path = CURRICULUM_DIR / "unit-07-baking-provenance-graphroots.ghz"
        doc7, ep7 = await verify_and_solve(u7_path)
        ok_sn7, sn7 = await call_mcp("gh2_snapshot", {"doc_identity": doc7, "session": spawned_session})
        assert ok_sn7
        crv_obj = next(
            o
            for o in sn7["objects"]
            if "CurveParameter" in (o.get("typeName") or "")
            or o.get("ioId") == "00000000-46a2-4908-8575-16ecfa63d203"
        )
        crv_id = crv_obj["instanceId"]

        bake_key = f"slice4_e2e_{uuid.uuid4().hex[:8]}"
        ok_b1, b1 = await call_mcp(
            "gh2_bake",
            {
                "session": spawned_session,
                "doc_identity": doc7,
                "expected_epoch": ep7,
                "rhino_doc_serial": rhino_serial,
                "object_ids": [crv_id],
                "bake_key": bake_key,
                "update_mode": "replace",
                "execution_id": str(uuid.uuid4()),
                "stamp_provenance": True,
            },
        )
        assert ok_b1 and b1.get("bakedCount") == 1, b1
        g1 = b1["bakedObjects"][0]["rhinoObjectGuid"]
        cleanup_rhino_ids.append(g1)

        ok_b2, b2 = await call_mcp(
            "gh2_bake",
            {
                "session": spawned_session,
                "doc_identity": doc7,
                "expected_epoch": ep7,
                "rhino_doc_serial": rhino_serial,
                "object_ids": [crv_id],
                "bake_key": bake_key,
                "update_mode": "replace",
                "execution_id": str(uuid.uuid4()),
                "stamp_provenance": True,
            },
        )
        deleted_guids = (
            b2.get("deletedRhinoGuids")
            if isinstance(b2.get("deletedRhinoGuids"), list)
            else (b2.get("executionReceipt") or {}).get("deletedRhinoGuids") or []
        )
        assert ok_b2 and deleted_guids == [g1], f"Expected exact deletedRhinoGuids == [{g1!r}], got {deleted_guids} in {b2}"
        g2 = b2["bakedObjects"][0]["rhinoObjectGuid"]
        cleanup_rhino_ids.append(g2)

        ok_prov, prov = await call_mcp(
            "gh2_provenance",
            {"session": spawned_session, "action": "check_staleness", "rhino_object_ids": [g2, g1], "verify_live": True},
        )
        assert ok_prov, prov
        ev = {o["rhinoObjectGuid"]: o for o in prov["objects"]}
        assert ev[g1]["status"] == "stale" and "superseded_by_rebake" in (ev[g1].get("reasons") or []), ev[g1]
        assert ev[g2]["status"] == "fresh", ev[g2]

        ok_gr_live, gr_live = await call_mcp(
            "gh2_graphroots_snapshot",
            {"session": spawned_session, "doc_identity": doc7, "version_basis": "file_bytes"},
        )
        assert ok_gr_live, gr_live

        push_out = scratch_work_dir / "unit07_e2e_push.json"
        ok_push, push_res = await call_mcp(
            "gh2_graphroots_push",
            {"session": spawned_session, "doc_identity": doc7, "output_path": str(push_out)},
        )
        assert ok_push and push_out.is_file(), push_res

        assert await safe_close_doc(doc7), f"Failed to close Unit 7 doc {doc7}"
        opened_docs.remove(doc7)

        ok_gr_off, gr_off = await call_mcp("gh2_graphroots_snapshot", {"path": str(u7_path)})
        assert ok_gr_off, gr_off
        assert _archive_projection(gr_live["snapshot"]) == _archive_projection(gr_off["snapshot"])

        report["checks"]["unit07ProvenanceAndGraphRoots"] = {
            "ok": True,
            "deletedFirstGuidOnReplace": True,
            "g1Status": ev[g1]["status"],
            "g2Status": ev[g2]["status"],
            "liveEqualsOffline": True,
            "pushBytes": push_out.stat().st_size,
        }
        report["ALL_PASSED"] = True
    except Exception as exc:
        report["error"] = f"{type(exc).__name__}: {exc}"
        report["traceback"] = traceback.format_exc()
    finally:
        for d_id in list(opened_docs):
            await safe_close_doc(d_id)

        cleanup_ownership_verified = await _verify_spawned_ownership()

        if cleanup_ownership_verified and cleanup_rhino_ids:
            try:
                guids_py = ",".join(repr(g) for g in cleanup_rhino_ids)
                await call_mcp(
                    "rhino_execute",
                    {
                        "session": spawned_session,
                        "code": f"import Rhino, System\ndoc = Rhino.RhinoDoc.ActiveDoc\nfor s in [{guids_py}]: doc.Objects.Delete(System.Guid(s), True)\n",
                    },
                )
            except Exception:
                pass

        if proc is not None and proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=15)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=10)

        post_pids = _running_rhino_pids()
        missing_preexisting = sorted(preexisting_pids - post_pids)
        spawned_still_running = bool(proc is not None and proc.pid in post_pids)
        report["cleanup"] = {
            "cleanupOwnershipVerified": cleanup_ownership_verified,
            "preexistingPreserved": len(missing_preexisting) == 0,
            "missingPreexistingPids": missing_preexisting,
            "spawnedProcessExited": not spawned_still_running,
        }
        if missing_preexisting or spawned_still_running or (cleanup_rhino_ids and not cleanup_ownership_verified):
            report["ALL_PASSED"] = False

        shutil.rmtree(scratch_data_dir, ignore_errors=True)
        shutil.rmtree(scratch_work_dir, ignore_errors=True)
        report_path.parent.mkdir(parents=True, exist_ok=True)
        report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")

    return report


def main() -> int:
    parser = argparse.ArgumentParser(description="Live Rhino 9 E2E verification for Rook GH2 Slice 4.")
    parser.add_argument("--report-path", type=Path, default=DEFAULT_REPORT_PATH)
    args = parser.parse_args()
    report = asyncio.run(run_e2e(report_path=args.report_path))
    print(
        json.dumps(
            {
                "ALL_PASSED": report.get("ALL_PASSED"),
                "spawnedSession": report.get("spawnedSession"),
                "checks": report.get("checks"),
                "cleanup": report.get("cleanup"),
                "error": report.get("error"),
            }
        )
    )
    return 0 if report.get("ALL_PASSED") else 1


if __name__ == "__main__":
    raise SystemExit(main())
