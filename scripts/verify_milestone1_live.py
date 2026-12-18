"""Ring 3 scripted live Rhino 8 / Rhino 9 verification harness for Rook 2.0 Milestone 1.

Exercises live RookNative HTTP routes + deterministic Pillar 1 reconciliation:
  --host rhino8 : CLineageObserver, CSceneGraph undo recovery, POST /usertext/object-set-batch,
                  Pass 1/2/3 reconciliation, POST /speckle/prepare-publish + staged .3dm File3dm check.
  --host rhino9 : Full native suite plus GH2 bridge readiness check (`GET /gh2/status`).

Usage:
  python scripts/verify_milestone1_live.py --host rhino8 [--port 9877]
  python scripts/verify_milestone1_live.py --host rhino9 [--port 9877]
"""

from __future__ import annotations

import argparse
import glob
import json
import os
import sys
import tempfile
import time
import uuid
from pathlib import Path
from typing import Any

import httpx

REPO_ROOT = Path(__file__).resolve().parents[1]
MCP_SRC = REPO_ROOT / "mcp_server" / "src"
if str(MCP_SRC) not in sys.path:
    sys.path.insert(0, str(MCP_SRC))

from rook.reconcile import (  # noqa: E402
    CanonicalSnapshotRecord,
    LineageFrame,
    ShapeMetrics,
    apply_tag_mutations,
    mint_canonical_uuid,
    reconcile_changes,
)
from rook.speckle.principals import PrincipalStorage  # noqa: E402


def _discover_port(preferred_host: str, explicit_port: int | None) -> tuple[int, str]:
    headers = {"X-Rook-Client": "rook-m1-verify"}
    if explicit_port:
        base = f"http://127.0.0.1:{explicit_port}"
        httpx.get(f"{base}/ping", headers=headers, timeout=5.0).raise_for_status()
        d = httpx.get(f"{base}/document", headers=headers, timeout=5.0)
        d.raise_for_status()
        return explicit_port, str((d.json().get("data") or {}).get("hostGenerationId") or "")

    roots = [
        Path(os.environ.get("LOCALAPPDATA", "")) / "Rook" / "discovery",
        Path(tempfile.gettempdir()) / "rook",
    ]
    candidates: list[dict[str, Any]] = []
    for root in roots:
        if not root.is_dir():
            continue
        for p in glob.glob(str(root / "instance-*-native.json")):
            try:
                doc = json.loads(Path(p).read_text(encoding="utf-8"))
                port = int(doc.get("port", 0))
                if port <= 0:
                    continue
                r = httpx.get(f"http://127.0.0.1:{port}/ping", headers=headers, timeout=3.0)
                if r.status_code == 200:
                    d = httpx.get(f"http://127.0.0.1:{port}/document", headers=headers, timeout=3.0)
                    ddata = (d.json().get("data") or {}) if d.status_code == 200 else {}
                    candidates.append(
                        {
                            "port": port,
                            "major": doc.get("rhinoMajorVersion"),
                            "hostGenerationId": ddata.get("hostGenerationId") or doc.get("hostGenerationId") or "",
                        }
                    )
            except Exception:
                continue

    want_major = 8 if preferred_host == "rhino8" else 9
    for c in candidates:
        if c.get("major") == want_major:
            return c["port"], str(c["hostGenerationId"])
    if candidates:
        c = candidates[0]
        print(
            f"WARNING: Requested {preferred_host} (major={want_major}); "
            f"using detected major={c.get('major')} on port {c['port']}"
        )
        return c["port"], str(c["hostGenerationId"])
    raise RuntimeError(f"Could not discover a running RookNative HTTP server for {preferred_host}")


class LiveClient:
    def __init__(self, port: int) -> None:
        self.base = f"http://127.0.0.1:{port}"
        self.client = httpx.Client(
            headers={"X-Rook-Client": "rook-m1-verify"},
            timeout=30.0,
        )

    def get(self, route: str, params: dict[str, Any] | None = None) -> dict[str, Any]:
        r = self.client.get(f"{self.base}{route}", params=params)
        r.raise_for_status()
        body = r.json()
        if not body.get("success"):
            raise RuntimeError(f"GET {route} failed: {body}")
        return body["data"]

    def post(self, route: str, payload: dict[str, Any]) -> dict[str, Any]:
        r = self.client.post(f"{self.base}{route}", json=payload)
        body = r.json()
        if r.status_code >= 400 or not body.get("success"):
            raise RuntimeError(f"POST {route} failed ({r.status_code}): {body}")
        return body["data"]

    def post_raw(self, route: str, payload: dict[str, Any]) -> tuple[int, dict[str, Any]]:
        r = self.client.post(f"{self.base}{route}", json=payload)
        return r.status_code, r.json()


def run_native_checks(api: LiveClient, host_gen_id: str) -> None:
    doc_info = api.get("/document")
    doc_sn = int(doc_info["documentSerialNumber"])
    print(f"[1/6] Connected to docSn={doc_sn}, hostGenerationId={host_gen_id}")

    created_ids: list[str] = []
    staged_file_path: Path | None = None

    try:
        b1 = api.post(
            "/create",
            {"type": "box", "origin": [0, 0, 0], "width": 2, "depth": 1, "height": 1, "documentSerialNumber": doc_sn},
        )
        b2 = api.post(
            "/create",
            {"type": "box", "origin": [1.5, 0, 0], "width": 2, "depth": 1, "height": 1, "documentSerialNumber": doc_sn},
        )
        id1 = str(b1["id"]).lower()
        id2 = str(b2["id"]).lower()
        created_ids.extend([id1, id2])

        canon1 = mint_canonical_uuid()
        canon2 = mint_canonical_uuid()

        # [2/6] Wholesale pre-validation & atomic POST /usertext/object-set-batch
        bad_code, bad_body = api.post_raw(
            "/usertext/object-set-batch",
            {
                "documentSerialNumber": doc_sn,
                "items": [
                    {"id": id1, "userStrings": {"rook:canonical_id": canon1}},
                    {"id": str(uuid.uuid4()), "userStrings": {"rook:canonical_id": canon2}},
                ],
            },
        )
        assert bad_code >= 400 and not bad_body.get("success"), f"Expected wholesale failure, got {bad_body}"
        read1 = api.post("/usertext/object-get", {"id": id1, "documentSerialNumber": doc_sn})
        assert "rook:canonical_id" not in read1.get("userStrings", {}), "Partial batch leaked!"

        batch_res = api.post(
            "/usertext/object-set-batch",
            {
                "documentSerialNumber": doc_sn,
                "items": [
                    {"id": id1, "userStrings": {"rook:canonical_id": canon1, "field_note": "Verify weld"}},
                    {"id": id2, "userStrings": {"rook:canonical_id": canon2}},
                ],
            },
        )
        assert batch_res["updatedCount"] == 2
        noop_res = api.post(
            "/usertext/object-set-batch",
            {
                "documentSerialNumber": doc_sn,
                "items": [{"id": id1, "userStrings": {"rook:canonical_id": canon1}}],
            },
        )
        assert noop_res["updatedCount"] == 0 and noop_res["noopCount"] == 1
        print("[2/6] POST /usertext/object-set-batch wholesale rejection, atomic stamp, and no-op verified.")

        # [3/6] BooleanUnion -> CLineageObserver frame + live inherited UserStrings + Pass 2 reconcile
        cursor0 = int(api.get("/session/lineage", {"docSn": doc_sn})["latestSeq"])
        bu = api.post(
            "/boolean",
            {
                "operation": "union",
                "ids": [id1, id2],
                "keepOriginals": False,
                "documentSerialNumber": doc_sn,
            },
        )
        merged_id = str(bu["resultIds"][0]).lower()
        created_ids = [merged_id]

        lineage = api.get("/session/lineage", {"docSn": doc_sn, "sinceSeq": cursor0})
        assert any(f.get("deleted") and f.get("added") for f in lineage["frames"]), f"Missing boolean lineage frame: {lineage}"

        # Read REAL live UserStrings from merged_id (verifies P0-1 inherited-attribute handling)
        merged_us = api.post("/usertext/object-get", {"id": merged_id, "documentSerialNumber": doc_sn})["userStrings"]
        before_snap = [
            CanonicalSnapshotRecord(
                canonical_id=canon1,
                rhino_object_guid=id1,
                shape=ShapeMetrics((0, 0, 0), (2, 1, 1)),
                field_note="Verify weld",
            ),
            CanonicalSnapshotRecord(
                canonical_id=canon2,
                rhino_object_guid=id2,
                shape=ShapeMetrics((1.5, 0, 0), (3.5, 1, 1)),
            ),
        ]
        after_snap = [
            CanonicalSnapshotRecord.from_user_strings_and_bounds(
                live_guid=merged_id,
                geometry_type="Brep",
                layer_path="Default",
                bbox_min=(0, 0, 0),
                bbox_max=(3.5, 1, 1),
                user_strings=merged_us,
            )
        ]
        frames = [LineageFrame.from_json(f) for f in lineage["frames"]]
        rep = reconcile_changes(before_snap, after_snap, frames, epoch=2)
        assert len(rep.matched) == 1, f"Expected BooleanUnion match in Pass 2, got {rep}"
        assert set(rep.matched[0].derived_from) == {canon1, canon2}, rep.matched[0]
        assert rep.matched[0].identity_source == "command_lineage"
        apply_tag_mutations(api.post, document_serial=doc_sn, mutations=rep.mutations)
        print("[3/6] CLineageObserver N:1 BooleanUnion + Pass 2 derived_from tagging verified.")

        # [4/6] Copy duplicate guard (`POST /copy`)
        copy_res = api.post(
            "/copy",
            {"ids": [merged_id], "offset": [5, 0, 0], "documentSerialNumber": doc_sn},
        )
        clone_id = str(copy_res["copies"][0]["newId"]).lower()
        created_ids.append(clone_id)

        m_attrs = api.post("/usertext/object-get", {"id": merged_id, "documentSerialNumber": doc_sn})["userStrings"]
        c_attrs = api.post("/usertext/object-get", {"id": clone_id, "documentSerialNumber": doc_sn})["userStrings"]
        m_rec = CanonicalSnapshotRecord.from_user_strings_and_bounds(
            live_guid=merged_id,
            geometry_type="Brep",
            layer_path="Default",
            bbox_min=(0, 0, 0),
            bbox_max=(3.5, 1, 1),
            user_strings=m_attrs,
        )
        c_rec = CanonicalSnapshotRecord.from_user_strings_and_bounds(
            live_guid=clone_id,
            geometry_type="Brep",
            layer_path="Default",
            bbox_min=(5, 0, 0),
            bbox_max=(8.5, 1, 1),
            user_strings=c_attrs,
        )
        rep_copy = reconcile_changes([m_rec], [m_rec, c_rec], epoch=3)
        assert len(rep_copy.copy_minted) == 1
        apply_tag_mutations(api.post, document_serial=doc_sn, mutations=rep_copy.mutations)
        print("[4/6] Duplicate-Canonical-ID Guard live POST /copy dedup verified.")

        # [5/6] Staged .3dm canonical UUID remapping verification under trusted PrincipalStorage tmp_dir
        local_app_data = os.environ.get("LOCALAPPDATA", "")
        trusted_data_root: Path | None = (
            Path(os.environ["ROOK_DATA_DIR"])
            if os.environ.get("ROOK_INSTALL_ROOT") and os.environ.get("ROOK_DATA_DIR")
            else (Path(local_app_data) / "Rook" / "data" if local_app_data else None)
        )
        storage = PrincipalStorage.for_principal(
            canonical_origin="https://app.speckle.systems",
            user_id="m1-live-verify",
            data_root=trusted_data_root,
        )
        storage.ensure_dirs()
        stage_name = f"m1_check_{uuid.uuid4().hex[:8]}.3dm"
        prep = api.post(
            "/speckle/prepare-publish",
            {
                "documentSerialNumber": doc_sn,
                "strictDocumentSerial": True,
                "expectedHostGenerationId": host_gen_id,
                "ids": [merged_id, clone_id],
                "stagingDir": str(storage.tmp_dir),
                "fileName": stage_name,
            },
        )
        staged_file_path = Path(prep["filePath"])
        assert prep["canonicalIdRemapCount"] == 2
        app_ids = {o["id"].lower(): o["speckleApplicationId"] for o in prep["objects"]}
        assert app_ids[merged_id] == rep.matched[0].canonical_id
        assert app_ids[clone_id] == rep_copy.copy_minted[0].canonical_id

        path_literal = repr(str(staged_file_path))
        inspect_code = (
            "import Rhino\n"
            f"f = Rhino.FileIO.File3dm.Read({path_literal})\n"
            "assert f is not None\n"
            "ids = sorted([str(o.Attributes.ObjectId).lower() for o in f.Objects])\n"
            "print(','.join(ids))\n"
        )
        exec_res = api.post(
            "/execute",
            {"code": inspect_code, "language": "python", "documentSerialNumber": doc_sn},
        )
        expected_ids = sorted([app_ids[merged_id].lower(), app_ids[clone_id].lower()])
        output_text = str(exec_res.get("output") or "")
        for eid in expected_ids:
            assert eid in output_text, f"Staged .3dm missing expected canonical UUID {eid}: {output_text}"
        print("[5/6] Staged .3dm File3dm.Read canonical UUID substitution verified.")

        # [6/6] Delete + Undo + CSceneGraph OnUnDeleteObject verification (poll async worker)
        api.post("/delete", {"ids": [merged_id, clone_id], "documentSerialNumber": doc_sn})
        api.post("/undo", {"documentSerialNumber": doc_sn})
        sg_nodes: list[Any] = []
        sg_ids: set[str] = set()
        deadline = time.monotonic() + 2.0
        while time.monotonic() < deadline:
            sg_res = api.get("/scene/graph", {"docSn": doc_sn})
            sg_nodes = sg_res.get("nodes") or sg_res.get("objects") or []
            sg_ids = {
                str(n.get("id") or n.get("uuid") or "").lower()
                for n in sg_nodes
                if isinstance(n, dict)
            }
            if merged_id in sg_ids and clone_id in sg_ids:
                break
            time.sleep(0.15)
        assert merged_id in sg_ids and clone_id in sg_ids, (
            f"Restored objects missing from CSceneGraph after /undo (OnUnDeleteObject): {sorted(sg_ids)}"
        )
        undo_state = api.post(
            "/execute",
            {
                "code": (
                    "import Rhino\n"
                    "d = Rhino.RhinoDoc.ActiveDoc\n"
                    "print('undo_active=', d.UndoActive, 'redo_active=', d.RedoActive)\n"
                ),
                "language": "python",
                "documentSerialNumber": doc_sn,
            },
        )
        undo_out = str(undo_state.get("output") or "")
        assert "undo_active= False redo_active= False" in undo_out, (
            f"POST /undo left UndoActive/RedoActive stuck true: {undo_out}"
        )
        print(f"[6/6] Undo + post-undo clean state + CSceneGraph OnUnDeleteObject verified (nodes={len(sg_nodes)}).")
    finally:
        if staged_file_path is not None and staged_file_path.exists():
            try:
                staged_file_path.unlink()
            except OSError:
                pass
        if created_ids:
            try:
                api.post("/delete", {"ids": created_ids, "documentSerialNumber": doc_sn})
            except Exception as exc:
                print(f"WARNING: Cleanup delete failed: {exc}")


def run_gh2_checks(api: LiveClient) -> None:
    print("[GH2] Querying GH2 readiness on Rhino 9 host (`GET /gh2/status`)...")
    status = api.get("/gh2/status")
    print(f"[GH2] Rhino 9 GH2 bridge reachable: {status.get('loaded', status)}")


def main() -> int:
    parser = argparse.ArgumentParser(description="Rook 2.0 Milestone 1 live verification")
    parser.add_argument("--host", choices=("rhino8", "rhino9"), required=True)
    parser.add_argument("--port", type=int, default=None)
    args = parser.parse_args()

    port, host_gen_id = _discover_port(args.host, args.port)
    api = LiveClient(port)
    run_native_checks(api, host_gen_id)
    if args.host == "rhino9":
        run_gh2_checks(api)
    print(f"ALL MILESTONE 1 LIVE CHECKS PASSED FOR {args.host.upper()}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
